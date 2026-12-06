using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace LeagueBackupper.Core.Diagnostics;

// The current pipelines are synchronous. Keep collection on their execution context;
// do not share a session across concurrent workers without adding synchronization.
public sealed class PerformanceStatistics : IDisposable
{
    private static readonly AsyncLocal<PerformanceStatistics?> Ambient = new();
    public static PerformanceStatistics? Current => Ambient.Value;
    private readonly PerformanceStatistics? _previous;
    private readonly string _reportPath;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Process _process = Process.GetCurrentProcess();
    private readonly long _allocatedStart = GC.GetTotalAllocatedBytes();
    private readonly int[] _gcStart = Enumerable.Range(0, 3).Select(GC.CollectionCount).ToArray();
    private readonly double _cpuStart;
    private readonly NativeIo? _ioStart;
    private long _nextSample;
    private string? _lastReadArchive;
    private bool _disposed;
    private long _readBytes;
    private long _writeBytes;
    public StatisticsReport Report { get; } = new();

    public PerformanceStatistics(string operation, string reportPath, Dictionary<string, string?> context)
    {
        _previous = Ambient.Value;
        _reportPath = Path.GetFullPath(reportPath);
        Report.Operation = operation;
        Report.Context = context;
        Report.StartedUtc = DateTimeOffset.UtcNow;
        Report.Runtime = RuntimeInformation.FrameworkDescription;
        Report.OS = RuntimeInformation.OSDescription;
        Report.ProcessId = Environment.ProcessId;
        Report.ProcessorCount = Environment.ProcessorCount;
        _cpuStart = _process.TotalProcessorTime.TotalSeconds;
        _ioStart = ReadNativeIo();
        try
        {
            Sample(true);
            Ambient.Value = this;
        }
        catch
        {
            _process.Dispose();
            throw;
        }
    }

    public void Complete() => Report.Status = "success";
    public void Fail(Exception exception)
    {
        Report.Status = "failed";
        Report.Error = exception.ToString();
    }

    public void Add(string name, long value = 1)
    {
        Report.Counters.TryGetValue(name, out long old);
        Report.Counters[name] = old + value;
    }

    public long Count(string name) => Report.Counters.GetValueOrDefault(name);
    public Measurement Measure(string name) => new(this, name);
    public void Elapsed(string name, long start)
    {
        if (!Report.Timings.TryGetValue(name, out var timing))
            Report.Timings.Add(name, timing = new TimingStatistics());
        double milliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        timing.Calls++;
        timing.TotalMilliseconds += milliseconds;
        timing.MaxMilliseconds = Math.Max(timing.MaxMilliseconds, milliseconds);
    }

    public void Observe(string name, long bytes)
    {
        if (!Report.Distributions.TryGetValue(name, out var sizes))
            Report.Distributions.Add(name, sizes = new SizeStatistics());
        sizes.Add(bytes);
    }

    public void Chunk(string kind, long bytes, bool isNew)
    {
        Add("chunks.references");
        Add(isNew ? "chunks.new" : "chunks.reused");
        Add(isNew ? "chunks.newBytes" : "chunks.reusedBytes", bytes);
        Observe("chunks.all", bytes);
        Observe("chunks.origin." + kind, bytes);
        Observe("chunks.origin." + kind + (isNew ? ".new" : ".reused"), bytes);
        Observe(isNew ? "chunks.new" : "chunks.reused", bytes);
    }

    public FileMeasurement File(string name, long length) => new(this, name, length);

    public Stream Track(Stream stream, string category, string path, bool leaveOpen = false)
    {
        string key = category + "|" + Path.GetFullPath(path);
        if (!Report.Streams.TryGetValue(key, out var statistics))
            Report.Streams.Add(key, statistics = new IoStatistics { Category = category, Path = Path.GetFullPath(path) });
        statistics.Opens++;
        return new StatisticsStream(stream, this, statistics, leaveOpen);
    }

    internal void Read(IoStatistics statistics, int requested, int actual, long position, long previousEnd, long start)
    {
        statistics.ReadCalls++;
        statistics.RequestedReadBytes += requested;
        statistics.ReadBytes += actual;
        statistics.ReadMilliseconds += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        statistics.ReadSizes.Add(actual);
        if (actual == 0) statistics.EndOfStreamReads++;
        if (actual > 0 && previousEnd >= 0 && position != previousEnd)
        {
            statistics.NonContiguousReads++;
            statistics.ReadGapBytes += Math.Abs(position - previousEnd);
            if (position < previousEnd) statistics.BackwardReads++;
        }
        // Cached runs expose both layers; total observed bytes count only the lower layer.
        if (statistics.Category != "zip.logical.read") _readBytes += actual;
        if (actual > 0 && statistics.Category is "zip.read" or "zip.file.read" or "pack.file.read")
        {
            if (_lastReadArchive != null && _lastReadArchive != statistics.Path) Add("zip.actualReadArchiveSwitches");
            _lastReadArchive = statistics.Path;
        }
        Sample();
    }

    internal void Written(IoStatistics statistics, int bytes, long start)
    {
        statistics.WriteCalls++;
        statistics.WriteBytes += bytes;
        statistics.WriteMilliseconds += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        statistics.WriteSizes.Add(bytes);
        _writeBytes += bytes;
        Sample();
    }

    private void Sample(bool force = false)
    {
        long ticks = _clock.ElapsedTicks;
        if (!force && ticks < _nextSample) return;
        _nextSample = ticks + Stopwatch.Frequency * 5;
        if (Report.Samples.Count >= 10000 && !force) return;
        _process.Refresh();
        Report.Samples.Add(new ProcessSample
        {
            ElapsedSeconds = _clock.Elapsed.TotalSeconds,
            AllocatedBytes = GC.GetTotalAllocatedBytes() - _allocatedStart,
            ManagedHeapBytes = GC.GetTotalMemory(false),
            WorkingSetBytes = _process.WorkingSet64,
            PrivateBytes = _process.PrivateMemorySize64,
            CpuSeconds = _process.TotalProcessorTime.TotalSeconds - _cpuStart,
            Collections = Enumerable.Range(0, 3).Select(i => GC.CollectionCount(i) - _gcStart[i]).ToArray(),
            ObservedStreamReadBytes = _readBytes,
            ObservedStreamWriteBytes = _writeBytes,
            ProcessIo = IoDelta(ReadNativeIo(), _ioStart)
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            Sample(true);
            Report.ElapsedSeconds = _clock.Elapsed.TotalSeconds;
            Report.FinishedUtc = DateTimeOffset.UtcNow;
            Directory.CreateDirectory(Path.GetDirectoryName(_reportPath)!);
            System.IO.File.WriteAllText(_reportPath, JsonSerializer.Serialize(Report, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"[statistics] {Report.Operation}: {Report.Status}; {Report.ElapsedSeconds:F2}s; " +
                              $"allocated {Report.Samples[^1].AllocatedBytes / 1048576.0:F1} MiB; " +
                              $"GC [{string.Join(", ", Report.Samples[^1].Collections)}]");
            foreach (var timing in Report.Timings.OrderByDescending(p => p.Value.TotalMilliseconds).Take(10))
                Console.WriteLine($"[statistics] {timing.Key}: {timing.Value.TotalMilliseconds / 1000:F3}s ({timing.Value.Calls} calls; inclusive)");
            Console.WriteLine($"[statistics] JSON: {_reportPath}");
        }
        catch (Exception exception)
        {
            // Diagnostics must not hide a backup/extraction exception or change its exit code.
            Console.Error.WriteLine($"[statistics] Cannot write report: {exception.Message}");
        }
        finally
        {
            Ambient.Value = _previous;
            _process.Dispose();
        }
    }

    public readonly struct Measurement : IDisposable
    {
        private readonly PerformanceStatistics _owner;
        private readonly string _name;
        private readonly long _start;
        internal Measurement(PerformanceStatistics owner, string name)
        {
            _owner = owner; _name = name; _start = Stopwatch.GetTimestamp();
        }
        public void Dispose() => _owner.Elapsed(_name, _start);
    }

    public sealed class FileMeasurement : IDisposable
    {
        private readonly PerformanceStatistics _owner;
        private readonly long _start = Stopwatch.GetTimestamp();
        private readonly long _allocated = GC.GetTotalAllocatedBytes();
        private readonly long _reads;
        private readonly long _writes;
        private readonly long _chunks;
        private readonly long _newChunks;
        private readonly FileStatistics _file;
        internal FileMeasurement(PerformanceStatistics owner, string name, long length)
        {
            _owner = owner; _file = new FileStatistics { Name = name, Length = length };
            _reads = owner._readBytes; _writes = owner._writeBytes;
            _chunks = owner.Count("chunks.references"); _newChunks = owner.Count("chunks.new");
        }
        public void Dispose()
        {
            _file.ElapsedMilliseconds = Stopwatch.GetElapsedTime(_start).TotalMilliseconds;
            _file.AllocatedBytes = GC.GetTotalAllocatedBytes() - _allocated;
            _file.StreamReadBytes = _owner._readBytes - _reads;
            _file.StreamWriteBytes = _owner._writeBytes - _writes;
            _file.ChunkReferences = _owner.Count("chunks.references") - _chunks;
            _file.NewChunks = _owner.Count("chunks.new") - _newChunks;
            _owner.Report.Files.Add(_file);
            _owner.Sample();
        }
    }

    private NativeIo? ReadNativeIo()
    {
        if (!OperatingSystem.IsWindows()) return null;
        return GetProcessIoCounters(_process.Handle, out var io) ? io : null;
    }

    private static ProcessIoStatistics? IoDelta(NativeIo? end, NativeIo? start)
    {
        if (end is not { } e || start is not { } s) return null;
        return new ProcessIoStatistics(e.ReadOperations - s.ReadOperations, e.WriteOperations - s.WriteOperations,
            e.OtherOperations - s.OtherOperations, e.ReadBytes - s.ReadBytes, e.WriteBytes - s.WriteBytes, e.OtherBytes - s.OtherBytes);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeIo
    {
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessIoCounters(IntPtr process, out NativeIo counters);
}

public sealed class StatisticsReport
{
    public int SchemaVersion { get; set; } = 1;
    public string Operation { get; set; } = "";
    public string Status { get; set; } = "incomplete";
    public string? Error { get; set; }
    public DateTimeOffset StartedUtc { get; set; }
    public DateTimeOffset FinishedUtc { get; set; }
    public double ElapsedSeconds { get; set; }
    public string Runtime { get; set; } = "";
    public string OS { get; set; } = "";
    public int ProcessId { get; set; }
    public int ProcessorCount { get; set; }
    public Dictionary<string, string?> Context { get; set; } = new();
    public Dictionary<string, long> Counters { get; } = new();
    public Dictionary<string, TimingStatistics> Timings { get; } = new();
    public Dictionary<string, SizeStatistics> Distributions { get; } = new();
    public Dictionary<string, IoStatistics> Streams { get; } = new();
    public List<FileStatistics> Files { get; } = new();
    public List<ProcessSample> Samples { get; } = new();
    public string[] Notes { get; } =
    [
        "Byte units are bytes; time units are explicitly named. MiB = 1048576 bytes.",
        "Timings are inclusive and overlap: never sum nested stages as total elapsed time.",
        "Stream reads measure bytes returned by the wrapped API, not physical disk traffic. FileStream/OS caching remains below this layer.",
        "ProcessIo uses Windows GetProcessIoCounters deltas, includes other process I/O (e.g. logging), and is NOT physical disk throughput.",
        "Seek distance / non-contiguous reads describe logical offsets, not actual HDD head movement.",
        "Sampling is activity-triggered at roughly 5 second intervals (max 10000 periodic samples), plus start/end; rates must use actual elapsed deltas.",
        "GC/allocation counters cover the process, including diagnostics; file statistics cover their named stage, not necessarily the entire file lifecycle.",
        "WAD parsing uses the original FileStream to preserve the LeagueToolkit API. Its bytes are not included in source.processing stream counts; its time is measured.",
        "No per-chunk traces or hash sets are retained by diagnostics. Entry-open and batch-prefetch time is nested in processOutput, not resolveAndOpenChunks; cross-file prefetch changes per-file attribution.",
        "On abrupt termination/power loss no final report is guaranteed. Failed files can have partial counters. Cached ZIP providers and batch payload are released at pipeline exit."
    ];
}

public sealed class TimingStatistics
{
    public long Calls { get; set; }
    public double TotalMilliseconds { get; set; }
    public double MaxMilliseconds { get; set; }
}

public sealed class SizeStatistics
{
    private static readonly long[] Limits = [0, 256, 1024, 4096, 16384, 65536, 262144, 1048576, 4194304, long.MaxValue];
    private static readonly string[] Labels = ["0", "1..256", "257..1024", "1025..4096", "4097..16384", "16385..65536", "65537..262144", "262145..1048576", "1048577..4194304", ">4194304"];
    public long Count { get; set; }
    public long Bytes { get; set; }
    public long MinBytes { get; set; }
    public long MaxBytes { get; set; }
    public double MeanBytes => Count == 0 ? 0 : (double)Bytes / Count;
    public Dictionary<string, SizeBucket> Buckets { get; } = Labels.ToDictionary(label => label, _ => new SizeBucket());
    public void Add(long bytes)
    {
        if (Count == 0) MinBytes = bytes;
        Count++; Bytes += bytes; MinBytes = Math.Min(MinBytes, bytes); MaxBytes = Math.Max(MaxBytes, bytes);
        int index = 0;
        while (bytes > Limits[index]) index++;
        var bucket = Buckets[Labels[index]];
        bucket.Count++; bucket.Bytes += bytes;
    }
}

public sealed class SizeBucket
{
    public long Count { get; set; }
    public long Bytes { get; set; }
}

public sealed class IoStatistics
{
    public string Category { get; set; } = "";
    public string Path { get; set; } = "";
    public long Opens { get; set; }
    public long Disposals { get; set; }
    public long ReadCalls { get; set; }
    public long RequestedReadBytes { get; set; }
    public long ReadBytes { get; set; }
    public long EndOfStreamReads { get; set; }
    public double ReadMilliseconds { get; set; }
    public long WriteCalls { get; set; }
    public long WriteBytes { get; set; }
    public double WriteMilliseconds { get; set; }
    public long SeekCalls { get; set; }
    public long PositionAssignments { get; set; }
    public long PositionChanges { get; set; }
    public long SeekDistanceBytes { get; set; }
    public double SeekMilliseconds { get; set; }
    public long NonContiguousReads { get; set; }
    public long BackwardReads { get; set; }
    public long ReadGapBytes { get; set; }
    public double DisposeMilliseconds { get; set; }
    public SizeStatistics ReadSizes { get; } = new();
    public SizeStatistics WriteSizes { get; } = new();
}

public sealed class FileStatistics
{
    public string Name { get; set; } = "";
    public long Length { get; set; }
    public double ElapsedMilliseconds { get; set; }
    public long AllocatedBytes { get; set; }
    public long StreamReadBytes { get; set; }
    public long StreamWriteBytes { get; set; }
    public long ChunkReferences { get; set; }
    public long NewChunks { get; set; }
}

public sealed class ProcessSample
{
    public double ElapsedSeconds { get; set; }
    public double CpuSeconds { get; set; }
    public long AllocatedBytes { get; set; }
    public long ManagedHeapBytes { get; set; }
    public long WorkingSetBytes { get; set; }
    public long PrivateBytes { get; set; }
    public int[] Collections { get; set; } = [];
    public long ObservedStreamReadBytes { get; set; }
    public long ObservedStreamWriteBytes { get; set; }
    public ProcessIoStatistics? ProcessIo { get; set; }
}

public sealed record ProcessIoStatistics(ulong ReadOperations, ulong WriteOperations, ulong OtherOperations,
    ulong ReadBytes, ulong WriteBytes, ulong OtherBytes);