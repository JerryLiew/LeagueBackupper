using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LeagueBackupper.Core;
using LeagueBackupper.Core.Diagnostics;
using LeagueBackupper.Core.MultiChunkFile;
using LeagueBackupper.Core.MultiChunkFileDataStorage;
using LeagueBackupper.Core.Structure;

namespace Test;

[TestClass]
public class IndexedHistoricalFileLookupTests
{
    private string _root = null!;
    private string Folder => Path.Combine(_root, "chunksinfo");
    private string Cache => Path.Combine(_root, ".cache", "files.json");
    private static string Hash(byte[] data) => Convert.ToHexString(MD5.HashData(data)).ToLowerInvariant();
    private static MultiChunkFileInfo Definition(byte[] bytes) => new()
    {
        FileHash = Hash(bytes), Length = bytes.Length,
        Chunks = new() { new() { Hash = Hash(bytes), Length = bytes.Length, Offset = 0 } }
    };
    private static PatchInfo Patch(string version, params byte[][] data) => new(version)
    { PatchFiles = data.Select((b, i) => new PatchFileInfo(i + ".bin", b.Length, Hash(b), version)).ToList() };
    private void Write(string version, params byte[][] bytes) => File.WriteAllText(Path.Combine(Folder, version + ".json"),
        JsonSerializer.Serialize(bytes.Select(Definition)), new UTF8Encoding(true));
    [TestInitialize] public void Init() { _root = Path.Combine(Path.GetTempPath(), "lb-index-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(Folder); }
    [TestCleanup] public void Cleanup() => Directory.Delete(_root, true);

    [TestMethod]
    public void ColdAndWarmIndexMatchStreamingLookupAndReleaseSourceHandles()
    {
        byte[] a = [1, 2, 3], b = [4, 5], missing = [9]; Write("one", a, b);
        var patch = Patch("two", a, b, missing);
        using var stats = new PerformanceStatistics("test", Path.Combine(_root, "stats.json"), new());
        var cold = new IndexedHistoricalFileLookup(Folder, Cache); cold.Init(patch);
        Assert.AreEqual(1L, stats.Count("history.indexMisses"));
        var warm = new IndexedHistoricalFileLookup(Folder, Cache); warm.Init(patch);
        Assert.AreEqual(1L, stats.Count("history.indexHits"));
        var old = new JsonHistoricalFileLookup(Folder); old.Init(patch);
        foreach (byte[] bytes in new[] { a, b, missing })
        {
            bool found = old.TryGet(Hash(bytes), out var expected);
            Assert.AreEqual(found, warm.TryGet(Hash(bytes), out var actual));
            if (found) Assert.AreEqual(JsonSerializer.Serialize(expected), JsonSerializer.Serialize(actual));
        }
        using var exclusive = new FileStream(Path.Combine(Folder, "one.json"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        stats.Complete();
    }

    [TestMethod]
    public void AdditionDeletionAndSameSizeSameTimestampModificationInvalidateIndex()
    {
        byte[] a = [1, 2], b = [3, 4]; Write("one", a);
        var patch = Patch("next", a, b);
        var index = new IndexedHistoricalFileLookup(Folder, Cache); index.Init(patch);
        string path = Path.Combine(Folder, "one.json"); DateTime time = File.GetLastWriteTimeUtc(path); long length = new FileInfo(path).Length;
        Write("one", b); Assert.AreEqual(length, new FileInfo(path).Length); File.SetLastWriteTimeUtc(path, time);
        index.Init(patch); Assert.IsFalse(index.TryGet(Hash(a), out _)); Assert.IsTrue(index.TryGet(Hash(b), out _));
        Write("two", a); index.Init(patch); Assert.IsTrue(index.TryGet(Hash(a), out _));
        File.Delete(Path.Combine(Folder, "two.json")); index.Init(patch); Assert.IsFalse(index.TryGet(Hash(a), out _));
    }

    [TestMethod]
    public void CorruptCacheRebuildsAndCurrentPatchIsExcluded()
    {
        byte[] a = [1], b = [2]; Write("one", a); Write("current", b);
        var patch = Patch("current", a, b);
        var index = new IndexedHistoricalFileLookup(Folder, Cache); index.Init(patch);
        Assert.IsFalse(index.TryGet(Hash(b), out _));
        File.WriteAllText(Cache, "broken index"); index.Init(patch);
        Assert.IsTrue(index.TryGet(Hash(a), out _));
        using var json = JsonDocument.Parse(File.ReadAllBytes(Cache));
        string payload = json.RootElement.GetProperty("Payload").GetString()!;
        Assert.AreEqual(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload))), json.RootElement.GetProperty("Sha256").GetString());
    }

    [TestMethod]
    public void InvalidHistoricalJsonDoesNotBecomeAReusableDefinition()
    {
        File.WriteAllText(Path.Combine(Folder, "one.json"), "[null]");
        Assert.ThrowsException<InvalidDataException>(() => new IndexedHistoricalFileLookup(Folder, Cache).Init(Patch("two", new byte[] { 1 })));
        Assert.IsFalse(File.Exists(Cache));
    }

    [TestMethod]
    public void NewVersionsOnlyIndexAddedManifestAndKeepExistingDefinitions()
    {
        byte[] a = [1], b = [2]; Write("one", a);
        var patch = Patch("next", a, b);
        var index = new IndexedHistoricalFileLookup(Folder, Cache); index.Init(patch);
        Write("two", b);
        using var stats = new PerformanceStatistics("test", Path.Combine(_root, "stats.json"), new());
        index.Init(patch);
        Assert.AreEqual(1L, stats.Count("history.indexIncrementalUpdates"));
        Assert.AreEqual(1L, stats.Count("history.indexBuiltManifests"));
        Assert.IsTrue(index.TryGet(Hash(a), out _)); Assert.IsTrue(index.TryGet(Hash(b), out _));
        stats.Complete();
    }

    [TestMethod]
    public void EmptyArrayAndNestedFileHashPropertyAreHandled()
    {
        byte[] a = [1]; var definition = Definition(a);
        string json = JsonSerializer.Serialize(new[] { definition });
        json = json.Replace("\"Chunks\":[{", "\"Metadata\":{\"FileHash\":\"not-the-key\"},\"Chunks\":[{");
        File.WriteAllText(Path.Combine(Folder, "one.json"), json);
        File.WriteAllText(Path.Combine(Folder, "empty.json"), "[]");
        var index = new IndexedHistoricalFileLookup(Folder, Cache); index.Init(Patch("next", a));
        Assert.IsTrue(index.TryGet(Hash(a), out var actual)); Assert.AreEqual(definition.Length, actual!.Length);
    }
}