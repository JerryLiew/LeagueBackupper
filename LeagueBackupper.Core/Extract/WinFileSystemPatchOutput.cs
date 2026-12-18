using LeagueBackupper.Core.Pipeline;
using LeagueBackupper.Core.Diagnostics;
using LeagueBackupper.Core.Structure;

namespace LeagueBackupper.Core.PatchOutput;

public class GameClientRebuilder : ExtractedPatchDataProcessor
{
    private readonly string _dstFolder;
    // A staging owner may request exclusive creates and record only files it owns.
    public Action<string>? OnExclusiveCreate { get; set; }

    public GameClientRebuilder(string exportTo)
    {
        _dstFolder = exportTo;
    }

    public override void Init(PatchInfo version)
    {
        if (!Directory.Exists(_dstFolder))
        {
            Directory.CreateDirectory(_dstFolder);
            Log.Info($"The destination folder for exporting version files does not exist, creat it now.");
        }
    }

    public override void ProcessPatchFileStream(PatchFileInfo patchFileInfo, Stream outputStream)
    {
        string root = Path.GetFullPath(_dstFolder);
        string fullPath = Path.GetFullPath(Path.Combine(root, patchFileInfo.Filename));
        string relative = Path.GetRelativePath(root, fullPath);
        if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar) || fullPath == root)
            throw new InvalidDataException("Output file path escapes the extraction directory.");
        string directoryName = Path.GetDirectoryName(fullPath)!;
        if (!Directory.Exists(directoryName))
        {
            Directory.CreateDirectory(directoryName);
        }

        using var file = OnExclusiveCreate == null ? File.Create(fullPath) : File.Open(fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        OnExclusiveCreate?.Invoke(fullPath);
        using var measured = PerformanceStatistics.Current?.Track(file, "output", fullPath, true);
        Stream fs = measured ?? file;
        byte[] buffer = new byte[1024 * 1024 * 2];
        Span<byte> asSpan = buffer.AsSpan();
        int readCnt = 0;
        while ((readCnt = outputStream.Read(asSpan)) > 0)
        {
            fs.Write(buffer, 0, readCnt);
        }
    }


    public override void Complete()
    {
        //nothing to do.
    }
}