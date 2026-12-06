namespace LeagueBackupper.Core;

public class AggregatedStream : Stream
{
    private readonly List<Stream> _subStreams;
    private readonly long _totalLength;
    private int _curIndex;
    private long _curChunkStart; // absolute start offset of _subStreams[_curIndex]

    public AggregatedStream(List<Stream> subStreams)
    {
        _subStreams = subStreams;
        _totalLength = subStreams.Sum(s => s.Length);
        _curIndex = 0;
        _curChunkStart = 0;
    }

    public override void Flush()
    {
        throw new NotSupportedException("Operation flush not supported.");
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (count == 0)
        {
            return 0;
        }

        int totalReadCnt = 0;
        while (count > 0 && _curIndex < _subStreams.Count)
        {
            Stream curSubStream = _subStreams[_curIndex];

            // Advance the cursor past fully-consumed chunks. In the sequential-read hot
            // path this is at most a single-step forward move, avoiding the O(chunks) scan.
            if (Position >= _curChunkStart + curSubStream.Length)
            {
                _curChunkStart += curSubStream.Length;
                _curIndex++;
                continue;
            }

            int posInCurSubStream = (int)(Position - _curChunkStart);
            if (curSubStream.Position != posInCurSubStream)
            {
                curSubStream.Seek(posInCurSubStream, SeekOrigin.Begin);
            }

            int readCnt = curSubStream.Read(buffer, offset, count);
            if (readCnt <= 0)
            {
                // End of current chunk; move to the next one.
                Position = _curChunkStart + curSubStream.Length;
                _curChunkStart += curSubStream.Length;
                _curIndex++;
                continue;
            }

            Position += readCnt;
            totalReadCnt += readCnt;
            offset += readCnt;
            count -= readCnt;
        }

        return totalReadCnt;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        if (origin != SeekOrigin.Begin)
        {
            throw new NotSupportedException($"Operation Seek with origin type:{origin} not supported.");
        }

        Position = offset;
        _curIndex = 0;
        _curChunkStart = 0;
        return Position;
    }

    public override void SetLength(long value)
    {
        throw new NotSupportedException("Operation SetLength not supported.");
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        throw new NotSupportedException("Operation Write not supported.");
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        foreach (var subSteam in _subStreams)
        {
            subSteam.Dispose();
        }
    }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => _totalLength;
    public override long Position { get; set; } = 0;
}