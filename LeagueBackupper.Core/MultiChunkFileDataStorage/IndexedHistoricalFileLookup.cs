using System.Security.Cryptography;
using System.Text.Json;
using LeagueBackupper.Core.Diagnostics;
using LeagueBackupper.Core.MultiChunkFile;
using LeagueBackupper.Core.Structure;

namespace LeagueBackupper.Core.MultiChunkFileDataStorage;

/// <summary>Disposable acceleration artifact; authoritative definitions remain in chunksinfo JSON.</summary>
public sealed class IndexedHistoricalFileLookup(string folder, string cacheFile) : IHistoricalFileLookup
{
    public sealed record Location(string Manifest, long Offset, int Length);
    public sealed class IndexData
    {
        public int Version { get; set; } = 1;
        public Dictionary<string, string> Sources { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, Location> Files { get; set; } = new(StringComparer.Ordinal);
    }
    public sealed record Envelope(string Payload, string Sha256);
    private readonly Dictionary<string, MultiChunkFileInfo> _matches = new(StringComparer.Ordinal);

    public void Init(PatchInfo patch)
    {
        using var timing = PerformanceStatistics.Current?.Measure("backup.historyLookupInit");
        _matches.Clear();
        if (!Directory.Exists(folder)) return;
        var paths = Directory.GetFiles(folder, "*.json").Where(p => Path.GetFileNameWithoutExtension(p) != patch.PatchVersion)
            .Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var locks = new List<FileStream>();
        try
        {
            var sources = new Dictionary<string, string>(StringComparer.Ordinal);
            using (PerformanceStatistics.Current?.Measure("backup.historyIndexSourceValidation"))
            foreach (string path in paths)
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("Historical manifest cannot be a reparse point.");
                var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                locks.Add(input);
                sources.Add(Path.GetFileName(path), Convert.ToHexString(SHA256.HashData(input)));
                PerformanceStatistics.Current?.Add("history.indexValidatedManifestBytes", input.Length);
            }
            IndexData? index = Load(sources);
            bool rebuild = index == null;
            if (rebuild || index!.Sources.Count != sources.Count)
            {
                using var build = PerformanceStatistics.Current?.Measure("backup.historyIndexBuild");
                index ??= new IndexData();
                for (int i = 0; i < paths.Length; i++)
                {
                    if (index.Sources.ContainsKey(Path.GetFileName(paths[i]))) continue;
                    var input = locks[i]; input.Position = 0;
                    if (input.Length > int.MaxValue) throw new InvalidDataException("Historical manifest exceeds supported index buffer size.");
                    byte[] bytes = new byte[(int)input.Length]; input.ReadExactly(bytes);
                    IndexManifest(bytes, Path.GetFileName(paths[i]), index.Files);
                    PerformanceStatistics.Current?.Add("history.indexBuiltManifests");
                }
                index.Sources = sources;
                Save(index);
                PerformanceStatistics.Current?.Add(rebuild ? "history.indexMisses" : "history.indexIncrementalUpdates");
            }
            else PerformanceStatistics.Current?.Add("history.indexHits");

            var streams = paths.Select((p, i) => (Name: Path.GetFileName(p), Stream: locks[i])).ToDictionary(p => p.Name, p => p.Stream);
            using var lookup = PerformanceStatistics.Current?.Measure("backup.historyIndexReadDefinitions");
            foreach (string hash in patch.PatchFiles.Select(f => f.Hash).Distinct(StringComparer.Ordinal))
            {
                if (!index!.Files.TryGetValue(hash, out var location)) continue;
                if (!streams.TryGetValue(location.Manifest, out var input) || location.Offset < 0 || location.Length <= 0 ||
                    location.Offset > input.Length || location.Length > input.Length - location.Offset)
                    throw new InvalidDataException("Historical index location out of bounds.");
                input.Position = location.Offset;
                byte[] bytes = new byte[location.Length]; input.ReadExactly(bytes);
                var definition = JsonSerializer.Deserialize<MultiChunkFileInfo>(bytes) ?? throw new InvalidDataException("Null indexed definition.");
                if (definition.FileHash != hash) throw new InvalidDataException("Historical index hash mismatch.");
                _matches.Add(hash, definition);
                PerformanceStatistics.Current?.Add("history.indexDefinitionBytes", bytes.Length);
            }
            PerformanceStatistics.Current?.Add("history.matchingFileHashes", _matches.Count);
        }
        finally { foreach (var input in locks) input.Dispose(); }
    }

    private IndexData? Load(Dictionary<string, string> sources)
    {
        try
        {
            if (!File.Exists(cacheFile)) return null;
            if ((File.GetAttributes(cacheFile) & FileAttributes.ReparsePoint) != 0) throw new IOException("Cache reparse point.");
            var envelope = JsonSerializer.Deserialize<Envelope>(File.ReadAllBytes(cacheFile));
            if (envelope == null) return null;
            byte[] bytes = System.Text.Encoding.UTF8.GetBytes(envelope.Payload);
            if (Convert.ToHexString(SHA256.HashData(bytes)) != envelope.Sha256) return null;
            var index = JsonSerializer.Deserialize<IndexData>(bytes);
            // Additions can be indexed incrementally. Deletion/change requires a full
            // rebuild because a deleted first occurrence may have duplicates elsewhere.
            if (index?.Version != 1 || index.Sources == null || index.Files == null ||
                index.Sources.Any(p => !sources.TryGetValue(p.Key, out string? value) || value != p.Value)) return null;
            if (index.Files.Any(p => p.Value == null || !index.Sources.ContainsKey(p.Value.Manifest) || p.Value.Offset < 0 || p.Value.Length <= 0)) return null;
            return index;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            PerformanceStatistics.Current?.Add("history.indexReadFailures"); return null;
        }
    }

    private void Save(IndexData index)
    {
        string temporary = cacheFile + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(cacheFile))!);
            if (File.Exists(cacheFile) && (File.GetAttributes(cacheFile) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Cache reparse point.");
            string payload = JsonSerializer.Serialize(index);
            var envelope = new Envelope(payload, Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(payload))));
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { JsonSerializer.Serialize(output, envelope); output.Flush(true); }
            File.Move(temporary, cacheFile, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { PerformanceStatistics.Current?.Add("history.indexWriteFailures"); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static void IndexManifest(byte[] bytes, string name, Dictionary<string, Location> files)
    {
        int bom = bytes.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf }) ? 3 : 0;
        var reader = new Utf8JsonReader(bytes.AsSpan(bom));
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray) throw new InvalidDataException("Historical manifest must be an array.");
        long start = -1; string? hash = null; bool ended = false;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.StartObject && reader.CurrentDepth == 1)
            { start = reader.TokenStartIndex + bom; hash = null; }
            else if (reader.TokenType == JsonTokenType.PropertyName && reader.CurrentDepth == 2 && reader.ValueTextEquals("FileHash"u8))
            {
                if (!reader.Read() || reader.TokenType != JsonTokenType.String || hash != null) throw new InvalidDataException("Invalid historical file hash.");
                hash = reader.GetString();
            }
            else if (reader.TokenType == JsonTokenType.EndObject && reader.CurrentDepth == 1)
            {
                if (start < 0 || string.IsNullOrEmpty(hash)) throw new InvalidDataException("Missing historical file hash.");
                files.TryAdd(hash, new Location(name, start, checked((int)(reader.BytesConsumed + bom - start)))); start = -1;
            }
            else if (reader.TokenType == JsonTokenType.EndArray && reader.CurrentDepth == 0) ended = true;
            else if (reader.CurrentDepth == 1 && start < 0) throw new InvalidDataException("Invalid top-level historical element.");
        }
        if (!ended || start >= 0) throw new InvalidDataException("Incomplete historical manifest.");
    }

    public bool TryGet(string hash, out MultiChunkFileInfo? definition) => _matches.TryGetValue(hash, out definition);
}