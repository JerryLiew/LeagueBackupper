using System.IO.Compression;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LeagueBackupper.Core.MultiChunkFile;
using LeagueBackupper.Core.Pack;
using LeagueBackupper.Core.Structure;

namespace LeagueBackupper.Core.Layout;

/// <summary>Metadata-only layout simulation. Never opens source files for writing.</summary>
public static class RepositoryLayoutAnalyzer
{
    private sealed class Chunk(string hash, long length, int source, long offset)
    {
        public string Hash = hash;
        public long Length = length;
        public int Source = source;
        public long Offset = offset;
        public BigInteger Versions;
        public ulong BatchXor;
        public ulong BatchSum;
        public long First = long.MaxValue;
        public long References;
    }

    private sealed record Batch(string Version, int BudgetGiB, int[] Chunks, long Bytes, bool Oversized);
    private sealed record Layout(string Name, int[] Containers, long[] Offsets);
    public sealed record Metric(string Layout, string Version, int BudgetGiB, long Batches,
        long ContainerVisits, long ExactRanges, long MergedRanges, long RequiredBytes, long ReadBytes, long GapBytes);

    public static void Run(string repository, string reports, Action<string>? progress = null,
        LayoutAnalysisSettings? settings = null, IReadOnlyDictionary<string, ILayoutCandidateGenerator>? generators = null)
    {
        settings ??= new LayoutAnalysisSettings();
        settings.Validate();
        generators ??= LayoutGenerators.Defaults();
        foreach (string id in settings.CandidateAlgorithms)
            if (!generators.ContainsKey(id)) throw new ArgumentException($"Unknown layout algorithm: {id}");
        repository = Path.GetFullPath(repository); reports = Path.GetFullPath(reports);
        PackRepositoryMigration.EnsureSeparatePaths(repository, reports);
        if (Directory.Exists(reports) || File.Exists(reports)) throw new IOException("Report directory must not exist.");
        var started = DateTimeOffset.UtcNow;
        var chunks = new List<Chunk>();
        var ids = new Dictionary<string, int>(StringComparer.Ordinal);
        string infoPath = Path.Combine(repository, "info.json");
        var info = JsonSerializer.Deserialize<RepoInfo>(File.ReadAllText(infoPath)) ?? throw new InvalidDataException("Invalid info.json.");
        var versions = info.PatchVersions ?? throw new InvalidDataException("No versions.");
        if (versions.Count == 0 || versions.Distinct().Count() != versions.Count) throw new InvalidDataException("Empty/duplicate versions.");
        var inputs = new Dictionary<string, string>();
        void Audit(string path)
        {
            var file = new FileInfo(path);
            if ((file.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Reparse points are not supported.");
            string value = $"{file.Length}:{file.LastWriteTimeUtc.Ticks}";
            if (file.Extension.Equals(".json", StringComparison.OrdinalIgnoreCase))
            {
                using var input = File.OpenRead(path);
                value += ":" + Convert.ToHexString(SHA256.HashData(input));
            }
            inputs.Add(path, value);
        }
        Audit(infoPath);
        bool isPack = PackRepositoryMigration.IsPack(repository);
        if (isPack) { PackRepository.RequirePack(repository); Audit(Path.Combine(repository, PackRepositoryMigration.MarkerName)); }
        string pattern = isPack ? "*.lbp" : "*.zip";
        var sourceFiles = Directory.GetFiles(Path.Combine(repository, "data"), pattern).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        if (sourceFiles.Length == 0) throw new InvalidDataException("No source data containers.");
        for (int source = 0; source < sourceFiles.Length; source++)
        {
            string path = sourceFiles[source]; Audit(path);
            progress?.Invoke($"Indexing container {source + 1}/{sourceFiles.Length}: {Path.GetFileName(path)}");
            if (isPack)
            {
                using var pack = new PackFile(path);
                foreach (var entry in pack.Entries)
                {
                    if (!ids.TryAdd(entry.Hash, chunks.Count)) throw new InvalidDataException("Duplicate chunk hash.");
                    chunks.Add(new Chunk(entry.Hash, entry.Length, source, entry.Offset));
                }
                continue;
            }
            using var input = File.OpenRead(path);
            using var archive = new ZipArchive(input, ZipArchiveMode.Read);
            long offset = 16;
            foreach (var entry in archive.Entries)
            {
                if (entry.Name != entry.FullName || entry.Name.Length != 32 || !entry.Name.All(Uri.IsHexDigit))
                    throw new InvalidDataException("Unexpected chunk name.");
                if (!ids.TryAdd(entry.Name, chunks.Count)) throw new InvalidDataException("Duplicate chunk hash.");
                chunks.Add(new Chunk(entry.Name, entry.Length, source, offset));
                offset = checked(offset + entry.Length);
            }
        }
        var batches = new List<Batch>();
        long ordinal = 0;
        int[] budgets = settings.BudgetsGiB;
        for (int v = 0; v < versions.Count; v++)
        {
            string version = versions[v];
            if (Path.GetFileName(version) != version) throw new InvalidDataException("Invalid version.");
            progress?.Invoke($"Reading manifests and planning batches {v + 1}/{versions.Count}: {version}");
            string patchPath = Path.Combine(repository, "patches", version + ".json");
            string chunkPath = Path.Combine(repository, "chunksinfo", version + ".json");
            Audit(patchPath); Audit(chunkPath);
            var patch = JsonSerializer.Deserialize<PatchInfo>(File.ReadAllText(patchPath))!;
            var definitions = JsonSerializer.Deserialize<List<MultiChunkFileInfo>>(File.ReadAllText(chunkPath))!
                .DistinctBy(f => f.FileHash).ToDictionary(f => f.FileHash);
            var requests = new List<int>();
            foreach (var file in patch.PatchFiles)
            {
                if (!definitions.TryGetValue(file.Hash, out var definition) || file.Length != definition.Length)
                    throw new InvalidDataException("Invalid file definition.");
                long total = 0;
                foreach (var reference in definition.Chunks)
                {
                    if (!ids.TryGetValue(reference.Hash, out int id) || reference.Length != chunks[id].Length)
                        throw new InvalidDataException("Missing chunk or length mismatch: " + reference.Hash);
                    total = checked(total + reference.Length);
                    var chunk = chunks[id];
                    chunk.Versions |= BigInteger.One << v;
                    chunk.First = Math.Min(chunk.First, ordinal++);
                    chunk.References++;
                    requests.Add(id);
                }
                if (total != file.Length) throw new InvalidDataException("Invalid file chunk sum.");
            }
            for (int b = 0; b < budgets.Length; b++)
            {
                long budget = budgets[b] * 1024L * 1024 * 1024;
                var current = new HashSet<int>(); long bytes = 0;
                void Flush(bool oversized = false)
                {
                    if (current.Count == 0) return;
                    int batchId = batches.Count + 1;
                    ulong token = Mix((ulong)batchId);
                    foreach (int id in current)
                    {
                        if (budgets[b] == settings.AffinityBudgetGiB)
                        {
                            chunks[id].BatchXor ^= token;
                            chunks[id].BatchSum = unchecked(chunks[id].BatchSum + token);
                        }
                    }
                    batches.Add(new Batch(version, budgets[b], current.ToArray(), bytes, oversized));
                    current.Clear(); bytes = 0;
                }
                foreach (int id in requests)
                {
                    long length = chunks[id].Length;
                    if (length == 0 || current.Contains(id)) continue;
                    if (length > budget)
                    {
                        Flush(); current.Add(id); bytes = length; Flush(true); continue;
                    }
                    if (length > budget - bytes) Flush();
                    current.Add(id); bytes += length;
                }
                Flush();
            }
        }
        Directory.CreateDirectory(reports);
        File.WriteAllText(Path.Combine(reports, "input-audit.json"), JsonSerializer.Serialize(inputs, new JsonSerializerOptions { WriteIndented = true }));
        int count = chunks.Count;
        var historical = new Layout("historical-virtual-raw", chunks.Select(c => c.Source).ToArray(), chunks.Select(c => c.Offset).ToArray());
        var metrics = new List<Metric>();
        void Evaluate(Layout layout)
        {
            progress?.Invoke($"Simulating {layout.Name}, {batches.Count} batches");
            var rows = new List<Metric>();
            foreach (var batch in batches)
            {
                int[] sorted = (int[])batch.Chunks.Clone();
                Array.Sort(sorted, (a, b) =>
                {
                    int compare = layout.Containers[a].CompareTo(layout.Containers[b]);
                    return compare != 0 ? compare : layout.Offsets[a].CompareTo(layout.Offsets[b]);
                });
                long visits = 0, exact = 0, merged = 0, read = 0, gapTotal = 0;
                int container = -1; long exactEnd = -1, rangeStart = -1, end = -1, gaps = 0;
                foreach (int id in sorted)
                {
                    int pack = layout.Containers[id]; long offset = layout.Offsets[id], length = chunks[id].Length;
                    if (pack != container) visits++;
                    if (pack != container || offset != exactEnd) exact++;
                    exactEnd = offset + length;
                    long gap = offset - end;
                    if (pack != container || gap < 0 || gap > settings.MergeGapKiB * 1024L || gaps + gap > settings.MergeGapBudgetKiB * 1024L ||
                        offset + length - rangeStart > settings.ReadRangeMiB * 1024L * 1024)
                    {
                        merged++; read += length; rangeStart = offset; end = offset + length; gaps = 0;
                    }
                    else { gaps += gap; gapTotal += gap; read += gap + length; end = offset + length; }
                    container = pack;
                }
                rows.Add(new Metric(layout.Name, batch.Version, batch.BudgetGiB, 1, visits, exact, merged, batch.Bytes, read, gapTotal));
            }
            foreach (var group in rows.GroupBy(r => (r.Version, r.BudgetGiB)))
                metrics.Add(new Metric(layout.Name, group.Key.Version, group.Key.BudgetGiB, group.Count(),
                    group.Sum(r => r.ContainerVisits), group.Sum(r => r.ExactRanges), group.Sum(r => r.MergedRanges),
                    group.Sum(r => r.RequiredBytes), group.Sum(r => r.ReadBytes), group.Sum(r => r.GapBytes)));
            File.WriteAllText(Path.Combine(reports, "metrics.json"), JsonSerializer.Serialize(metrics, new JsonSerializerOptions { WriteIndented = true }));
        }
        Evaluate(historical);
        var profiles = chunks.Select((c, id) => new LayoutChunkProfile(id, c.Versions, c.First, c.BatchXor, c.BatchSum)).ToArray();
        foreach (string algorithm in settings.CandidateAlgorithms)
        {
            string name = algorithm == "batch-affinity" ? $"batch-affinity-{settings.AffinityBudgetGiB}g" : algorithm;
            if (Path.GetFileName(name) != name || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new ArgumentException("Invalid candidate name.");
            var containers = new int[count]; var offsets = new long[count];
            var seen = new HashSet<int>();
            int pack = 0; long position = 16;
            using (var plan = new StreamWriter(Path.Combine(reports, name + ".tsv"), false, new UTF8Encoding(false)))
            {
                plan.WriteLine("Hash\tLength\tContainer\tOffset\tSourceContainer\tSourceOffset");
                foreach (int id in generators[algorithm].Order(profiles))
                {
                    if (id < 0 || id >= count || !seen.Add(id)) throw new InvalidDataException("Layout generator returned invalid/duplicate chunk IDs.");
                    var chunk = chunks[id];
                    if (chunk.Length > settings.ContainerGiB * 1024L * 1024 * 1024)
                        throw new InvalidDataException("Chunk exceeds configured container size; increase ContainerGiB.");
                    if (position > 16 && chunk.Length > settings.ContainerGiB * 1024L * 1024 * 1024 - (position - 16)) { pack++; position = 16; }
                    containers[id] = pack; offsets[id] = position;
                    plan.WriteLine($"{chunk.Hash}\t{chunk.Length}\t{pack}\t{position}\t{Path.GetFileName(sourceFiles[chunk.Source])}\t{chunk.Offset}");
                    position = checked(position + chunk.Length);
                }
            }
            if (seen.Count != count) throw new InvalidDataException("Layout generator omitted chunks.");
            Evaluate(new Layout(name, containers, offsets));
        }
        // Recheck the exact input list plus all observed input identities; no payload scanning.
        var after = new Dictionary<string, string>();
        foreach (var pair in inputs)
        {
            var file = new FileInfo(pair.Key);
            string value = $"{file.Length}:{file.LastWriteTimeUtc.Ticks}";
            if (file.Extension.Equals(".json", StringComparison.OrdinalIgnoreCase))
            { using var input = File.OpenRead(pair.Key); value += ":" + Convert.ToHexString(SHA256.HashData(input)); }
            after.Add(pair.Key, value);
        }
        if (!inputs.OrderBy(p => p.Key).SequenceEqual(after.OrderBy(p => p.Key)) ||
            !sourceFiles.SequenceEqual(Directory.GetFiles(Path.Combine(repository, "data"), pattern).Order(StringComparer.OrdinalIgnoreCase)))
            throw new IOException("Inputs changed while analyzing; discard these results.");
        var summary = new
        {
            Status = "success", Repository = repository, Versions = versions.Count, UniqueChunks = count,
            PayloadBytes = chunks.Sum(c => c.Length), UnreferencedChunks = chunks.Count(c => c.References == 0),
            ChunkReferences = chunks.Sum(c => c.References), Batches = batches.Count,
            StartedUtc = started, FinishedUtc = DateTimeOffset.UtcNow,
            Settings = settings,
            Notes = new[]
            {
                "Metadata-only simulation, no payload read, physical disk offsets, HDD seeks, elapsed-time prediction or output correctness verification.",
                isPack ? "Pack baseline uses exact container offsets, not physical disk locations." : "Historical ZIP entries are modeled as contiguous uncompressed payloads per ZIP; ZIP headers/compression/fragmentation excluded.",
                $"Candidates are no-duplication raw layouts with {settings.ContainerGiB} GiB payload containers; larger chunks are rejected.",
                "All versions have equal evaluation weight, ordered as info.json. Plans contain each repository chunk exactly once, including unreferenced chunks.",
                $"Batch-affinity uses paired 64-bit membership fingerprints at {settings.AffinityBudgetGiB} GiB (collision possible), not exact graph partitioning or a claim of optimality.",
                $"Merged ranges model {settings.MergeGapKiB} KiB single gaps, {settings.MergeGapBudgetKiB} KiB total gaps, {settings.ReadRangeMiB} MiB ranges; larger chunks count as one logical range, not one I/O.",
                "Batch planning matches positive-length synchronous payload budget behavior; oversized chunks are modeled as dedicated streaming batches.",
                "Repository data opened read-only; report and plans are outside input. Container lengths/timestamps and JSON SHA-256 rechecked, not payload hashes."
            }
        };
        File.WriteAllText(Path.Combine(reports, "summary.json"), JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }));
        progress?.Invoke($"Layout analysis complete: {reports}");
    }

    private static ulong Mix(ulong value)
    {
        value = unchecked((value ^ (value >> 30)) * 0xbf58476d1ce4e5b9UL);
        value = unchecked((value ^ (value >> 27)) * 0x94d049bb133111ebUL);
        return value ^ (value >> 31);
    }
}