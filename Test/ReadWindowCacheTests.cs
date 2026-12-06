using LeagueBackupper.Core;

namespace Test;

[TestClass]
public class ReadWindowCacheTests
{
    private sealed class ProbeStream : MemoryStream
    {
        public int Reads;
        public int MaxRead = int.MaxValue;
        public long BytesRead;
        public List<int> Requests { get; } = new();
        public ProbeStream(byte[] data) : base(data) { }
        public override int Read(Span<byte> buffer)
        {
            Reads++;
            Requests.Add(buffer.Length);
            int read = base.Read(buffer[..Math.Min(buffer.Length, MaxRead)]);
            BytesRead += read;
            return read;
        }
    }

    [TestMethod]
    public void SmallReadsAndSeeksReuseWindowWithoutTouchingBackingPosition()
    {
        using var inner = new ProbeStream(Enumerable.Range(0, 100).Select(i => (byte)i).ToArray());
        using var stream = new WindowedReadStream(inner, new ReadWindowCache(16, 32), true);
        Assert.AreEqual(0, inner.Reads);
        Assert.AreEqual(0, stream.Read(Span<byte>.Empty));
        Assert.AreEqual(0, stream.ReadByte());
        Assert.AreEqual(16L, inner.Position);
        stream.Position = 8;
        Assert.AreEqual(8, stream.ReadByte());
        stream.Seek(-5, SeekOrigin.Current);
        Assert.AreEqual(4, stream.ReadByte());
        Assert.AreEqual(1, inner.Reads);
        stream.Seek(-1, SeekOrigin.End);
        Assert.AreEqual(99, stream.ReadByte());
        Assert.AreEqual(-1, stream.ReadByte());
        stream.Position = 200;
        Assert.AreEqual(0, stream.Read(new byte[3]));
        Assert.ThrowsException<IOException>(() => stream.Seek(-1, SeekOrigin.Begin));
        stream.Dispose();
        Assert.IsTrue(inner.CanRead);
        Assert.ThrowsException<ObjectDisposedException>(() => stream.ReadByte());
    }

    [TestMethod]
    public void SharedBudgetEvictsOldWindowAndCanRevisitEachStream()
    {
        var cache = new ReadWindowCache(16, 16);
        using var first = new WindowedReadStream(new MemoryStream(new byte[] { 1, 2, 3 }), cache);
        using var second = new WindowedReadStream(new MemoryStream(new byte[] { 4, 5, 6 }), cache);
        Assert.AreEqual(1, first.ReadByte());
        Assert.AreEqual(4, second.ReadByte());
        Assert.AreEqual(2, first.ReadByte());
        Assert.AreEqual(5, second.ReadByte());
        Assert.AreEqual(16, cache.AllocatedBytes);
        first.Dispose();
        second.Dispose();
        Assert.AreEqual(0, cache.AllocatedBytes);
    }

    [TestMethod]
    public void AdaptiveWindowGrowsForConsumedSequentialDataAndResetsOnRandomJump()
    {
        using var inner = new ProbeStream(new byte[512]);
        using var stream = new WindowedReadStream(inner, new ReadWindowCache(64, 128, 8), true);
        for (int i = 0; i < 121; i++) Assert.AreEqual(0, stream.ReadByte());
        CollectionAssert.AreEqual(new[] { 8, 16, 32, 64, 64 }, inner.Requests.ToArray());
        stream.Position = 300;
        Assert.AreEqual(0, stream.ReadByte());
        Assert.AreEqual(8, inner.Requests[^1]);
        stream.Position = 450;
        Assert.AreEqual(0, stream.ReadByte());
        Assert.AreEqual(8, inner.Requests[^1]);
    }

    [TestMethod]
    public void JumpingToWindowEndWithoutConsumingItDoesNotTriggerGrowth()
    {
        using var inner = new ProbeStream(new byte[512]);
        using var stream = new WindowedReadStream(inner, new ReadWindowCache(64, 128, 8));
        stream.ReadByte();
        stream.Position = 8;
        stream.ReadByte();
        CollectionAssert.AreEqual(new[] { 8, 8 }, inner.Requests.ToArray());
    }

    [TestMethod]
    public void BackwardRereadsDoNotCountAsSequentialConsumptionForGrowth()
    {
        using var inner = new ProbeStream(new byte[512]);
        using var stream = new WindowedReadStream(inner, new ReadWindowCache(64, 128, 8));
        stream.ReadByte();
        stream.Position = 0;
        for (int i = 0; i < 9; i++) stream.ReadByte();
        CollectionAssert.AreEqual(new[] { 8, 8 }, inner.Requests.ToArray());
    }

    [TestMethod]
    public void MediumRequestBypassesSmallReadAheadWithoutOverreading()
    {
        using var inner = new ProbeStream(new byte[512]);
        using var stream = new WindowedReadStream(inner, new ReadWindowCache(64, 128, 8));
        Assert.AreEqual(20, stream.Read(new byte[20]));
        Assert.AreEqual(20L, inner.BytesRead);
        Assert.AreEqual(20, inner.Requests.Single());
    }

    [TestMethod]
    public void SparseZipHeaderStyleReadsUseLessReadAheadThanFixedWindow()
    {
        byte[] data = new byte[4 * 1024 * 1024];
        using var adaptiveInner = new ProbeStream(data);
        using var fixedInner = new ProbeStream(data);
        using var adaptive = new WindowedReadStream(adaptiveInner, new ReadWindowCache(), true);
        using var fixedWindow = new WindowedReadStream(fixedInner,
            new ReadWindowCache(initialWindowSize: ReadWindowCache.DefaultWindowSize), true);
        for (int position = 0; position < 3 * 1024 * 1024; position += 300000)
        {
            adaptive.Position = position;
            fixedWindow.Position = position;
            byte[] first = new byte[30];
            byte[] second = new byte[30];
            Assert.AreEqual(30, adaptive.Read(first));
            Assert.AreEqual(30, fixedWindow.Read(second));
            CollectionAssert.AreEqual(first, second);
        }
        Assert.AreEqual(adaptiveInner.Reads, fixedInner.Reads);
        Assert.AreEqual(fixedInner.BytesRead / 32, adaptiveInner.BytesRead);
    }

    [TestMethod]
    public void RandomizedAdaptiveReadsWithEvictionsAndShortReadsMatchBytes()
    {
        byte[] data = new byte[4097];
        new Random(97).NextBytes(data);
        var cache = new ReadWindowCache(128, 128, 8);
        using var a = new WindowedReadStream(new ProbeStream(data) { MaxRead = 23 }, cache);
        using var b = new WindowedReadStream(new ProbeStream(data) { MaxRead = 17 }, cache);
        var random = new Random(77);
        for (int i = 0; i < 2000; i++)
        {
            Stream stream = i % 2 == 0 ? a : b;
            int position = random.Next(data.Length + 10);
            int count = random.Next(1, 200);
            stream.Position = position;
            byte[] result = new byte[count];
            int total = 0, read;
            while (total < count && (read = stream.Read(result.AsSpan(total))) > 0) total += read;
            int expected = Math.Min(count, Math.Max(0, data.Length - position));
            Assert.AreEqual(expected, total);
            CollectionAssert.AreEqual(data.Skip(position).Take(expected).ToArray(), result.Take(total).ToArray());
            Assert.IsTrue(cache.AllocatedBytes <= 128);
        }
    }

    [TestMethod]
    public void RandomizedSeeksReadsAndLargeBypassesMatchOriginalBytes()
    {
        byte[] bytes = new byte[2049];
        new Random(31).NextBytes(bytes);
        using var original = new MemoryStream(bytes);
        using var stream = new WindowedReadStream(new ProbeStream(bytes) { MaxRead = 19 }, new ReadWindowCache(32, 64));
        var random = new Random(17);
        for (int i = 0; i < 2000; i++)
        {
            int position = random.Next(bytes.Length + 30);
            original.Position = position;
            stream.Position = position;
            int requested = random.Next(0, 100);
            byte[] expected = new byte[requested];
            int expectedRead = original.Read(expected);
            byte[] actual = new byte[requested];
            int total = 0, read;
            while (total < requested && (read = stream.Read(actual.AsSpan(total))) > 0) total += read;
            Assert.AreEqual(expectedRead, total);
            CollectionAssert.AreEqual(expected, actual);
            Assert.AreEqual(original.Position, stream.Position);
        }
    }
}