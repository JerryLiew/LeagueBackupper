using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using LeagueBackupper.Core;
using LeagueBackupper.Core.DataBlock;
using LeagueBackupper.Core.MultiChunkFile;
using LeagueBackupper.Core.MultiChunkFileDataStorage;
using LeagueBackupper.Core.PatchOutput;
using LeagueBackupper.Core.Pipeline;
using LeagueBackupper.Core.Structure;

namespace Test;

[TestClass]
public class ReleaseRegressionTests
{
    private string _root = null!;
    [TestInitialize] public void Init() { _root = Path.Combine(Path.GetTempPath(), "lb-release-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(_root); }
    [TestCleanup] public void Cleanup() => Directory.Delete(_root, true);

    [TestMethod]
    public void ExtractOverwriteTruncatesOldTailAndSupportsEmptyFile()
    {
        var output = new GameClientRebuilder(_root);
        string path = Path.Combine(_root, "file.bin");
        File.WriteAllBytes(path, new byte[100]);
        output.ProcessPatchFileStream(new PatchFileInfo("file.bin", 3, "", "test"), new MemoryStream([1, 2, 3]));
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, File.ReadAllBytes(path));
        output.ProcessPatchFileStream(new PatchFileInfo("file.bin", 0, "", "test"), new MemoryStream());
        Assert.AreEqual(0L, new FileInfo(path).Length);
    }

    [TestMethod]
    public void ExtractRejectsParentAndAbsoluteOutsidePaths()
    {
        var output = new GameClientRebuilder(_root);
        foreach (string name in new[] { "../escape.bin", Path.Combine(Path.GetDirectoryName(_root)!, "escape.bin") })
            Assert.ThrowsException<InvalidDataException>(() => output.ProcessPatchFileStream(new PatchFileInfo(name, 1, "", "test"), new MemoryStream([1])));
    }

    [TestMethod]
    public void OneHundredArchivesReadOnlyAndCrossArchiveBatchReconstructionWork()
    {
        string data = Path.Combine(_root, "data"); Directory.CreateDirectory(data);
        var chunks = new List<ChunkInfo>(); var expected = new List<byte>();
        for (int i = 0; i < 100; i++)
        {
            byte[] bytes = BitConverter.GetBytes(i);
            string hash = Convert.ToHexString(MD5.HashData(bytes)).ToLowerInvariant();
            string path = Path.Combine(data, i.ToString("D3") + ".zip");
            using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
            { using var entry = archive.CreateEntry(hash, CompressionLevel.NoCompression).Open(); entry.Write(bytes); }
            chunks.Insert(0, new ChunkInfo { Hash = hash, Length = bytes.Length });
            expected.InsertRange(0, bytes);
        }
        using var provider = new ZipFilesChunkDataProvider().WithFolder(data);
        // Read-share locks would reject the earlier read/write File.Open overload.
        var locks = Directory.GetFiles(data).Select(p => new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.Read)).ToList();
        try
        {
            provider.Init("test");
            using var batch = new BatchChunkDataProvider(provider, 32, provider.GetReadOrder);
            batch.Configure(chunks);
            using var input = new SequentialChunkStream(chunks, batch.OpenRead, expected.Count);
            using var result = new MemoryStream(); input.CopyTo(result);
            CollectionAssert.AreEqual(expected.ToArray(), result.ToArray());
        }
        finally { foreach (var file in locks) file.Dispose(); }
    }

    [TestMethod]
    public void EnsureSupportedVersionRejectsOneXRepository()
    {
        var repo = Path.Combine(_root, "repo-1x");
        Directory.CreateDirectory(repo);
        File.WriteAllText(Path.Combine(repo, "info.json"),
            JsonSerializer.Serialize(new RepoInfo { Version = "1.4.0.0", PatchVersions = new() }));

        var exception = Assert.ThrowsException<InvalidDataException>(() => Shared.EnsureSupportedVersion(repo));
        StringAssert.Contains(exception.Message, "1.x repositories are not supported");
    }

    [TestMethod]
    public void EnsureSupportedVersionAcceptsTwoRepository()
    {
        var repo = Path.Combine(_root, "repo-2x");
        Directory.CreateDirectory(repo);
        File.WriteAllText(Path.Combine(repo, "info.json"),
            JsonSerializer.Serialize(new RepoInfo { Version = RepoInfo.CurrentFormatVersion, PatchVersions = new() }));

        Shared.EnsureSupportedVersion(repo);
        Shared.LoadRepoInfo(repo);
        Assert.AreEqual(RepoInfo.CurrentFormatVersion, Shared.RepoInfo.Version);
    }

    [TestMethod]
    public void BackupRecordsImportOrderAndBlockDependencies()
    {
        var repo = Path.Combine(_root, "repo-dependency");
        Directory.CreateDirectory(Path.Combine(repo, "data"));
        File.WriteAllText(Path.Combine(repo, "info.json"), JsonSerializer.Serialize(new RepoInfo
        {
            Version = RepoInfo.CurrentFormatVersion,
            PatchVersions = new(),
            PatchDependencies = new()
        }));

        RunBackup(repo, "1.0", new() { ["shared.bin"] = [1, 2, 3] });
        RunBackup(repo, "2.0", new() { ["shared.bin"] = [1, 2, 3], ["added.bin"] = [4, 5] });
        RunBackup(repo, "3.0", new() { ["added.bin"] = [4, 5] });

        Shared.LoadRepoInfo(repo);
        CollectionAssert.AreEqual(new[] { "1.0", "2.0", "3.0" }, Shared.RepoInfo.PatchVersions!.ToArray());
        Assert.AreEqual(0, Shared.RepoInfo.PatchDependencies!["1.0"].Count);
        CollectionAssert.AreEqual(new[] { "1.0" }, Shared.RepoInfo.PatchDependencies["2.0"].ToArray());
        CollectionAssert.AreEqual(new[] { "2.0" }, Shared.RepoInfo.PatchDependencies["3.0"].ToArray());
    }

    private static void RunBackup(string repo, string version, Dictionary<string, byte[]> files)
    {
        Shared.LoadRepoInfo(repo);
        var pipeline = new PatchBackupPipeline(
            new FakeClientDataProvider(version, files),
            new JsonPatchManager(Path.Combine(repo, "patches")),
            new DefaultPathDataStorager(
                new ZipChunkDataStorager(Path.Combine(repo, "data")),
                new ZippedDataBlockChecker().WithZipFilesFolder(Path.Combine(repo, "data")),
                new JsonPatchMultiChunkFileInfoManager(Path.Combine(repo, "chunksinfo"))));
        pipeline.ClientVersionFetched += _ => { };
        pipeline.Backup();
    }

    private sealed class FakeClientDataProvider : ClientDataProvider
    {
        private readonly string _version;
        private readonly Dictionary<string, byte[]> _files;

        public FakeClientDataProvider(string version, Dictionary<string, byte[]> files)
        {
            _version = version;
            _files = files;
        }

        public override string GetClientVersion() => _version;

        public override List<ClientFileInfo> EnumerateFiles() => _files
            .Select(file => new ClientFileInfo { Filename = file.Key, Length = file.Value.Length })
            .ToList();

        public override Stream GetClientFileStream(string filename) => new MemoryStream(_files[filename]);

        public override byte[] GetClientFileHash(string filename) => MD5.HashData(_files[filename]);
    }
}