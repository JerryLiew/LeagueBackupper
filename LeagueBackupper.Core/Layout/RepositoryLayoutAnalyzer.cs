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
        public ulong[] BatchXor = new ulong[3];
        public ulong[] BatchSum = new ulong[3];
        public long First = long.MaxValue;
        public long References;
    }

    private sealed record Batch(string Version, int BudgetGiB, int[] Chunks, long Bytes, bool Oversized);
    private sealed record Layout(string Name, int[] Containers, long[] Offsets);
    public sealed record Metric(string Layout, string Version, int BudgetGiB, long Batches,
        long ContainerVisits, long ExactRanges, long MergedRanges, long RequiredBytes, long ReadBytes, long GapBytes);

    public static void Run(string repository, string reports, Action<string>? progress = null)
    {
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
        var zipFiles = Directory.GetFiles(Path.Combine(repository, "data"), "*.zip").Order(StringComparer.OrdinalIgnoreCase).ToArray();
        if (zipFiles.Length == 0) throw new InvalidDataException("This analyzer expects a ZIP repository.");
        for (int source = 0; source < zipFiles.Length; source++)
        {
            string path = zipFiles[source]; Audit(path);
            progress?.Invoke($"Indexing ZIP {source + 1}/{zipFiles.Length}: {Path.GetFileName(path)}");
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
        int[] budgets = [2, 4, 8];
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
                        chunks[id].BatchXor[b] ^= token;
                        chunks[id].BatchSum[b] = unchecked(chunks[id].BatchSum[b] + token);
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
                    if (pack != container || gap < 0 || gap > 256 * 1024 || gaps + gap > 2L * 1024 * 1024 ||
                        offset + length - rangeStart > 8L * 1024 * 1024)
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
        var orders = new (string Name, Func<IEnumerable<int>> Order)[]
        {
            ("historical-repacked", () => Enumerable.Range(0, count)),
            ("first-use", () => Enumerable.Range(0, count).OrderBy(id => chunks[id].First).ThenBy(id => id)),
            ("version-affinity", () => Enumerable.Range(0, count).OrderBy(id => chunks[id].Versions).ThenBy(id => chunks[id].First)),
            ("batch-affinity-4g", () => Enumerable.Range(0, count).OrderBy(id => chunks[id].Versions)
                .ThenBy(id => chunks[id].BatchXor[1]).ThenBy(id => chunks[id].BatchSum[1]).ThenBy(id => chunks[id].First))
        };
        foreach (var candidate in orders)
        {
            var containers = new int[count]; var offsets = new long[count];
            int pack = 0; long position = 16;
            using (var plan = new StreamWriter(Path.Combine(reports, candidate.Name + ".tsv"), false, new UTF8Encoding(false)))
            {
                plan.WriteLine("Hash\tLength\tContainer\tOffset\tSourceZip\tSourceOrdinalOffset");
                foreach (int id in candidate.Order())
                {
                    var chunk = chunks[id];
                    if (position > 16 && chunk.Length > 4L * 1024 * 1024 * 1024 - (position - 16)) { pack++; position = 16; }
                    containers[id] = pack; offsets[id] = position;
                    plan.WriteLine($"{chunk.Hash}\t{chunk.Length}\t{pack}\t{position}\t{Path.GetFileName(zipFiles[chunk.Source])}\t{chunk.Offset}");
                    position = checked(position + chunk.Length);
                }
            }
            Evaluate(new Layout(candidate.Name, containers, offsets));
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
            !zipFiles.SequenceEqual(Directory.GetFiles(Path.Combine(repository, "data"), "*.zip").Order(StringComparer.OrdinalIgnoreCase)))
            throw new IOException("Inputs changed while analyzing; discard these results.");
        var summary = new
        {
            Status = "success", Repository = repository, Versions = versions.Count, UniqueChunks = count,
            PayloadBytes = chunks.Sum(c => c.Length), UnreferencedChunks = chunks.Count(c => c.References == 0),
            ChunkReferences = chunks.Sum(c => c.References), Batches = batches.Count,
            StartedUtc = started, FinishedUtc = DateTimeOffset.UtcNow,
            Notes = new[]
            {
                "Metadata-only simulation, no payload read, physical disk offsets, HDD seeks, elapsed-time prediction or output correctness verification.",
                "Historical ZIP entry ordinals are modeled as contiguous uncompressed payloads per ZIP; ZIP headers/compression/fragmentation excluded.",
                "Candidates are no-duplication raw layouts with 4 GiB payload containers; oversized chunks occupy one container.",
                "All versions have equal evaluation weight, ordered as info.json. Plans contain each repository chunk exactly once, including unreferenced chunks.",
                "Batch-affinity uses paired 64-bit membership fingerprints (collision possible), not exact graph partitioning or a claim of optimality.",
                "Merged ranges model 256 KiB single gaps, 2 MiB total gaps, 8 MiB ranges; chunks larger than 8 MiB count as one logical range, not one I/O.",
                "Batch planning matches positive-length synchronous payload budget behavior; oversized chunks are modeled as dedicated streaming batches.",
                "Repository data opened read-only; report and plans are outside input. Input ZIP lengths/timestamps and JSON SHA-256 rechecked, not payload hashes."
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