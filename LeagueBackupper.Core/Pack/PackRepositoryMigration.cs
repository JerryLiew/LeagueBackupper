using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using LeagueBackupper.Core.Diagnostics;
using LeagueBackupper.Core.MultiChunkFile;
using LeagueBackupper.Core.Structure;

namespace LeagueBackupper.Core.Pack;

public static class PackRepositoryMigration
{
    public const string MarkerName = "pack-format.json";
    public static bool IsPack(string repository) => File.Exists(Path.Combine(repository, MarkerName));

    public static void ValidateMarker(string repository)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(repository, MarkerName)));
        if (document.RootElement.GetProperty("Format").GetString() != "LeagueBackupper.Pack" ||
            document.RootElement.GetProperty("Version").GetInt32() != 1)
            throw new InvalidDataException("Unsupported Pack repository version.");
    }

    public static void EnsureSeparatePaths(string source, string destination)
    {
        string a = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
        string b = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase) ||
            b.StartsWith(a + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            a.StartsWith(b + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Source/destination must be separate, non-nested directories.");
        foreach (string path in new[] { a, b })
        {
            string? current = path;
            while (current != null)
            {
                if ((Directory.Exists(current) || File.Exists(current)) &&
                    (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Reparse points are not allowed for repository migration.");
                current = Path.GetDirectoryName(current);
            }
        }
    }

    public static void Migrate(string source, string destination, Action<string>? progress = null)
        => MigrateCore(source, destination, progress, null);

    internal static void MigrateCore(string source, string destination, Action<string>? progress,
        Action<string>? beforePublish)
    {
        source = Path.GetFullPath(source); destination = Path.GetFullPath(destination);
        EnsureSeparatePaths(source, destination);
        if (!Directory.Exists(source)) throw new DirectoryNotFoundException(source);
        if (Directory.Exists(destination) || File.Exists(destination)) throw new IOException("Destination must not exist; overwrite is forbidden.");
        if (IsPack(source)) throw new IOException("Source must be a ZIP repository.");
        foreach (var item in Directory.EnumerateFileSystemEntries(source, "*", SearchOption.AllDirectories))
            if ((File.GetAttributes(item) & FileAttributes.ReparsePoint) != 0) throw new IOException("Source contains a reparse point.");
        string[] zipFiles = Directory.GetFiles(Path.Combine(source, "data"), "*.zip").Order(StringComparer.OrdinalIgnoreCase).ToArray();
        if (zipFiles.Length == 0) throw new InvalidDataException("No source ZIP files.");
        // Keep every existing source file read-locked until publication. Ordinary
        // writers/deleters cannot change them while they are being copied/verified.
        using var sourceLocks = new SourceReadLocks(source);
        var before = Snapshot(source);
        string staging = destination + ".incomplete-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        Directory.CreateDirectory(staging);
        try
        {
            Directory.CreateDirectory(Path.Combine(staging, "data"));
            foreach (string directory in new[] { "patches", "chunksinfo" })
            {
                Directory.CreateDirectory(Path.Combine(staging, directory));
                foreach (string path in Directory.GetFiles(Path.Combine(source, directory), "*.json"))
                    File.Copy(path, Path.Combine(staging, directory, Path.GetFileName(path)), false);
            }
            File.Copy(Path.Combine(source, "info.json"), Path.Combine(staging, "info.json"), false);
            var entries = new Dictionary<string, long>(StringComparer.Ordinal);
            int packIndex = 0;
            foreach (string zipPath in zipFiles)
            {
                progress?.Invoke($"Converting {Path.GetFileName(zipPath)} ({packIndex + 1}/{zipFiles.Length})");
                string packPath = Path.Combine(staging, "data", $"pack-{packIndex++:D6}.lbp");
                using (var input = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024))
                using (var archive = new ZipArchive(input, ZipArchiveMode.Read))
                using (var writer = new PackFileWriter(packPath))
                {
                    foreach (var entry in archive.Entries)
                    {
                        if (entry.FullName != entry.Name || !entries.TryAdd(entry.Name, entry.Length))
                            throw new InvalidDataException("Duplicate chunk or unexpected ZIP entry path.");
                        using var stream = entry.Open();
                        writer.Add(entry.Name, entry.Length, stream);
                        PerformanceStatistics.Current?.Add("migration.copiedChunks");
                        PerformanceStatistics.Current?.Add("migration.copiedBytes", entry.Length);
                    }
                    writer.Complete();
                }
                progress?.Invoke($"Verifying {Path.GetFileName(packPath)}");
                using var pack = new PackFile(packPath);
                pack.VerifyPayloads();
            }
            VerifyManifests(staging, entries);
            if (!before.OrderBy(p => p.Key).SequenceEqual(Snapshot(source).OrderBy(p => p.Key)))
                throw new IOException("Source repository changed during migration; destination not published.");
            File.WriteAllText(Path.Combine(staging, "source-audit.json"), JsonSerializer.Serialize(before,
                new JsonSerializerOptions { WriteIndented = true }));
            File.WriteAllText(Path.Combine(staging, MarkerName), JsonSerializer.Serialize(new
            {
                Format = "LeagueBackupper.Pack", Version = 1, MigrationVerifiedUtc = DateTimeOffset.UtcNow,
                Source = source, PackCount = packIndex, UniqueChunks = entries.Count
            }, new JsonSerializerOptions { WriteIndented = true }));
            beforePublish?.Invoke(staging);
            if (beforePublish == null && System.Version.TryParse(JsonSerializer.Deserialize<RepoInfo>(File.ReadAllText(Path.Combine(staging, "info.json")))!.Version, out var format) && format.Major == 2)
                RepositoryStorageAnalyzer.Record(staging);
            if (!before.OrderBy(p => p.Key).SequenceEqual(Snapshot(source).OrderBy(p => p.Key)))
                throw new IOException("Source changed before publication.");
            Directory.Move(staging, destination);
            progress?.Invoke($"Published verified Pack repository: {destination}");
        }
        catch (Exception exception)
        {
            throw new IOException($"Migration failed. Source was opened read-only. Incomplete output retained at {staging}", exception);
        }
    }

    internal sealed class SourceReadLocks : IDisposable
    {
        private readonly List<FileStream> _handles = new();
        public SourceReadLocks(string source)
        {
            try
            {
                foreach (string path in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
                    _handles.Add(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read));
            }
            catch { Dispose(); throw; }
        }
        public void Dispose() { foreach (var handle in _handles) handle.Dispose(); }
    }

    internal static Dictionary<string, string> Snapshot(string root)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            var file = new FileInfo(path);
            string identity = $"{file.Length}:{file.LastWriteTimeUtc.Ticks}";
            if (file.Extension.Equals(".json", StringComparison.OrdinalIgnoreCase))
            {
                using var input = File.OpenRead(path);
                identity += ":" + Convert.ToHexString(SHA256.HashData(input));
            }
            result.Add(Path.GetRelativePath(root, path), identity);
        }
        return result;
    }

    internal static void VerifyManifests(string root, Dictionary<string, long> entries)
    {
        var info = JsonSerializer.Deserialize<RepoInfo>(File.ReadAllText(Path.Combine(root, "info.json")))
            ?? throw new InvalidDataException("Missing repository information.");
        foreach (string version in info.PatchVersions ?? throw new InvalidDataException("Missing versions."))
        {
            if (Path.GetFileName(version) != version) throw new InvalidDataException("Invalid version name.");
            var chunks = JsonSerializer.Deserialize<List<MultiChunkFileInfo>>(File.ReadAllText(Path.Combine(root, "chunksinfo", version + ".json")))!;
            var files = JsonSerializer.Deserialize<PatchInfo>(File.ReadAllText(Path.Combine(root, "patches", version + ".json")))!;
            var byHash = chunks.DistinctBy(c => c.FileHash).ToDictionary(c => c.FileHash);
            foreach (var file in files.PatchFiles)
            {
                if (!byHash.TryGetValue(file.Hash, out var definition) || definition.Length != file.Length)
                    throw new InvalidDataException("File manifest mismatch.");
                long total = 0;
                foreach (var chunk in definition.Chunks)
                {
                    if (!entries.TryGetValue(chunk.Hash, out long length) || length != chunk.Length || chunk.Length < 0)
                        throw new InvalidDataException($"Missing or invalid referenced chunk {chunk.Hash}");
                    total = checked(total + length);
                }
                if (total != file.Length) throw new InvalidDataException("File chunk lengths mismatch.");
            }
        }
    }
}