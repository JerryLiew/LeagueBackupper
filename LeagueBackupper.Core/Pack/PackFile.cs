using System.Buffers.Binary;
using System.Security.Cryptography;
using LeagueBackupper.Core.Diagnostics;

namespace LeagueBackupper.Core.Pack;

public sealed record PackEntry(string Hash, long Offset, long Length);

/// <summary>V1: 16-byte header, raw payloads, 32-byte index records, 64-byte footer. Little endian.</summary>
public sealed class PackFile : IDisposable
{
    internal static readonly byte[] Header = "LBPACK01\x01\0\0\0\0\0\0\0"u8.ToArray();
    internal static readonly byte[] FooterMagic = "LBPEND01"u8.ToArray();
    private readonly Stream _stream;
    public string Path { get; }
    public IReadOnlyList<PackEntry> Entries { get; }

    private readonly TransferSession? _verification;
    public PackFile(string path) : this(path, null) { }

    internal PackFile(string path, TransferSession? verification)
    {
        _verification = verification;
        Path = System.IO.Path.GetFullPath(path);
        Stream stream = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024);
        _stream = PerformanceStatistics.Current?.Track(stream, "pack.file.read", Path) ?? stream;
        try
        {
            using var timing = PerformanceStatistics.Current?.Measure("pack.loadIndex");
            if (_stream.Length < 80) throw new InvalidDataException("Pack is truncated.");
            Span<byte> header = stackalloc byte[16];
            _stream.ReadExactly(header);
            if (!header.SequenceEqual(Header)) throw new InvalidDataException("Unsupported Pack header/version.");
            _stream.Seek(-64, SeekOrigin.End);
            byte[] footer = new byte[64];
            _stream.ReadExactly(footer);
            if (!footer.AsSpan(0, 8).SequenceEqual(FooterMagic) || BinaryPrimitives.ReadInt64LittleEndian(footer.AsSpan(56)) != 1)
                throw new InvalidDataException("Pack completion marker/version is invalid.");
            long indexOffset = BinaryPrimitives.ReadInt64LittleEndian(footer.AsSpan(8));
            long count = BinaryPrimitives.ReadInt64LittleEndian(footer.AsSpan(16));
            if (indexOffset < 16 || count < 0 || count > int.MaxValue ||
                count > (_stream.Length - 80) / 32 || indexOffset != _stream.Length - 64 - count * 32)
                throw new InvalidDataException("Pack index bounds are invalid.");
            _stream.Position = indexOffset;
            using var checksum = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var entries = new List<PackEntry>((int)count);
            var hashes = new HashSet<string>(StringComparer.Ordinal);
            byte[] indexBuffer = new byte[1024 * 1024];
            long nextOffset = 16;
            for (long i = 0; i < count;)
            {
                verification?.Check();
                int records = (int)Math.Min(indexBuffer.Length / 32, count - i);
                int bytes = records * 32;
                _stream.ReadExactly(indexBuffer.AsSpan(0, bytes));
                checksum.AppendData(indexBuffer.AsSpan(0, bytes));
                for (int n = 0; n < records; n++)
                {
                    ReadOnlySpan<byte> record = indexBuffer.AsSpan(n * 32, 32);
                    string hash = Convert.ToHexString(record[..16]).ToLowerInvariant();
                    long offset = BinaryPrimitives.ReadInt64LittleEndian(record[16..]);
                    long length = BinaryPrimitives.ReadInt64LittleEndian(record[24..]);
                    if (offset != nextOffset || length < 0 || offset > indexOffset || length > indexOffset - offset || !hashes.Add(hash))
                        throw new InvalidDataException("Pack contains invalid, overlapping, or duplicate entries.");
                    nextOffset = offset + length;
                    entries.Add(new PackEntry(hash, offset, length));
                }
                i += records;
            }
            if (nextOffset != indexOffset || !CryptographicOperations.FixedTimeEquals(checksum.GetHashAndReset(), footer.AsSpan(24, 32)))
                throw new InvalidDataException("Pack directory checksum or payload bounds mismatch.");
            Entries = entries;
        }
        catch { _stream.Dispose(); throw; }
    }

    public void ReadExactlyAt(long offset, Span<byte> buffer)
    {
        if (offset < 16 || offset > _stream.Length || buffer.Length > _stream.Length - offset)
            throw new InvalidDataException("Pack read outside file bounds.");
        if (_stream.Position != offset) _stream.Seek(offset, SeekOrigin.Begin);
        _stream.ReadExactly(buffer);
    }

    public Stream Open(PackEntry entry) => new EntryStream(this, entry);

    public void VerifyPayloads()
    {
        using var timing = PerformanceStatistics.Current?.Measure("pack.verifyPayloads");
        foreach (var entry in Entries)
        {
            _verification?.Check();
            using var input = Open(entry);
            string actual = Convert.ToHexString(MD5.HashData(input)).ToLowerInvariant();
            if (actual != entry.Hash) throw new InvalidDataException($"Pack payload checksum mismatch: {Path}, {entry.Hash}");
            PerformanceStatistics.Current?.Add("migration.verifiedChunks");
            PerformanceStatistics.Current?.Add("migration.verifiedBytes", entry.Length);
        }
    }

    public void Dispose() => _stream.Dispose();

    private sealed class EntryStream(PackFile owner, PackEntry entry) : Stream
    {
        private long _position;
        private bool _disposed;
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            owner._verification?.Check();
            ObjectDisposedException.ThrowIf(_disposed, this);
            int count = (int)Math.Min(buffer.Length, entry.Length - _position);
            if (count > 0) owner.ReadExactlyAt(entry.Offset + _position, buffer[..count]);
            _position += count;
            return count;
        }
        protected override void Dispose(bool disposing) { _disposed = true; base.Dispose(disposing); }
        public override bool CanRead => !_disposed;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => entry.Length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

/// <summary>Creates a new file only. Incomplete files have no valid footer; never overwrite.</summary>
public sealed class PackFileWriter : IDisposable
{
    internal TransferSession? Transfer { get; set; }
    private readonly FileStream _file;
    private readonly Stream _stream;
    private readonly List<PackEntry> _entries = new();
    private readonly HashSet<string> _hashes = new(StringComparer.Ordinal);
    private readonly byte[] _buffer = new byte[1024 * 1024];
    private bool _completed;
    private bool _faulted;

    public PackFileWriter(string path)
    {
        _file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024);
        _stream = PerformanceStatistics.Current?.Track(_file, "pack.write", path) ?? _file;
        try { _stream.Write(PackFile.Header); }
        catch { _stream.Dispose(); throw; }
    }

    public void Add(string hash, long length, Stream input)
    {
        if (_completed || _faulted) throw new InvalidOperationException("Pack completed or previously faulted.");
        try { AddCore(hash, length, input); }
        catch { _faulted = true; throw; }
    }

    private void AddCore(string hash, long length, Stream input)
    {
        byte[] hashBytes;
        try { hashBytes = Convert.FromHexString(hash); }
        catch (FormatException e) { throw new InvalidDataException("Invalid chunk hash.", e); }
        if (hashBytes.Length != 16 || length < 0 || !_hashes.Add(hash.ToLowerInvariant()))
            throw new InvalidDataException("Invalid or duplicate Pack entry.");
        long offset = _stream.Position;
        using var checksum = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        long remaining = length;
        while (remaining > 0)
        {
            int read = input.Read(_buffer, 0, (int)Math.Min(remaining, _buffer.Length));
            if (read == 0) throw new EndOfStreamException("Source chunk is truncated.");
            checksum.AppendData(_buffer, 0, read);
            _stream.Write(_buffer, 0, read);
            Transfer?.Advance(read);
            remaining -= read;
        }
        if (input.ReadByte() != -1 || !CryptographicOperations.FixedTimeEquals(checksum.GetHashAndReset(), hashBytes))
            throw new InvalidDataException($"Source chunk length/hash mismatch: {hash}");
        _entries.Add(new PackEntry(hash.ToLowerInvariant(), offset, length));
    }

    public void Complete()
    {
        if (_completed || _faulted) throw new InvalidOperationException("Pack completed or previously faulted.");
        long indexOffset = _stream.Position;
        using var checksum = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> record = stackalloc byte[32];
        foreach (var entry in _entries)
        {
            Convert.FromHexString(entry.Hash).CopyTo(record);
            BinaryPrimitives.WriteInt64LittleEndian(record[16..], entry.Offset);
            BinaryPrimitives.WriteInt64LittleEndian(record[24..], entry.Length);
            checksum.AppendData(record);
            _stream.Write(record);
        }
        Span<byte> footer = stackalloc byte[64];
        PackFile.FooterMagic.CopyTo(footer);
        BinaryPrimitives.WriteInt64LittleEndian(footer[8..], indexOffset);
        BinaryPrimitives.WriteInt64LittleEndian(footer[16..], _entries.Count);
        checksum.GetHashAndReset().CopyTo(footer[24..]);
        BinaryPrimitives.WriteInt64LittleEndian(footer[56..], 1);
        _stream.Write(footer);
        _stream.Flush();
        _file.Flush(true);
        _completed = true;
    }

    public void Dispose() => _stream.Dispose();
}