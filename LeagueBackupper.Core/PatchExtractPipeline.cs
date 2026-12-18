using System.Diagnostics;
using LeagueBackupper.Core.Diagnostics;
using System.Security.Cryptography.X509Certificates;
using LeagueBackupper.Core.Pipeline;
using LeagueBackupper.Core.Structure;

namespace LeagueBackupper.Core;

public class PatchExtractPipeline : IPatchExtractPipeline
{
    public  PatchManager PatchManager{get; private set;}
    public  PatchDataProvider PatchDataProvider{get; private set;}
    public  ExtractedPatchDataProcessor ExtractedPatchDataProcessor{get; private set;}
    private Stopwatch _timeCounter = new Stopwatch();

    public PatchExtractPipeline(PatchDataProvider patchDataProvider, PatchManager patchManager,
        ExtractedPatchDataProcessor extractedPatchDataProcessor)
    {
        PatchDataProvider = patchDataProvider;
        PatchManager = patchManager;
        ExtractedPatchDataProcessor = extractedPatchDataProcessor;
    }

    public void Extract(string clientVersion) => Extract(clientVersion, null);

    public void Extract(string clientVersion, TransferSession? session)
    {
        using var operation = PerformanceStatistics.Current?.Measure("extract.total");
        using var providerLifetime = PatchDataProvider;
        session?.Start();
        if (PatchDataProvider is MultiChunkFileDataStorage.DefaultPatchDataProvider provider)
            provider.SetSession(session);
        Log.Info($"Start extract. version:{clientVersion}");
        _timeCounter.Start();
        var containsVersion = PatchManager.ContainsPatch(clientVersion);
        if (!containsVersion)
        {
            throw new PatchNotFoundException(
                $"The clientVersion:{clientVersion} does not exists in version manager.");
        }

        PatchInfo patchInfo;
        using (PerformanceStatistics.Current?.Measure("extract.loadManifest"))
            patchInfo = PatchManager.GetPatchInfo(clientVersion);
        PerformanceStatistics.Current?.Add("files.input", patchInfo.PatchFiles.Count);
        PerformanceStatistics.Current?.Add("files.inputBytes", patchInfo.PatchFiles.Sum(file => file.Length));
        session?.Phase(TransferPhase.Indexing);
        ExtractedPatchDataProcessor.Init(patchInfo);
        using (PerformanceStatistics.Current?.Measure("extract.providerInit"))
            PatchDataProvider.Init(patchInfo);

        var versionFiles = patchInfo.PatchFiles;
        session?.Phase(ExtractedPatchDataProcessor is Extract.ExtractedDataValidator ? TransferPhase.Validating : TransferPhase.Restoring,
            versionFiles.Count, versionFiles.Sum(f => f.Length));
        foreach (var vf in versionFiles)
        {
            session?.Check();
            using var fileStatistics = PerformanceStatistics.Current?.File("extract:" + vf.Filename, vf.Length);
            Log.Info($"extracting:{vf.Filename} length:{vf.Length}");
            Stream resolved;
            using (PerformanceStatistics.Current?.Measure("extract.resolveAndOpenChunks"))
                resolved = PatchDataProvider.ResolvePatchFileStream(vf);
            using Stream stream = resolved;
            using var tracked = session == null ? null : new TransferReadStream(stream, session);
            using (PerformanceStatistics.Current?.Measure("extract.processOutput"))
                ExtractedPatchDataProcessor.ProcessPatchFileStream(vf, tracked ?? stream);
            session?.FileDone(vf.Length);
            PerformanceStatistics.Current?.Add("files.completed");
            PerformanceStatistics.Current?.Add("files.completedBytes", vf.Length);
        }

        session?.Publish();
        ExtractedPatchDataProcessor.Complete();
        session?.Complete();
        TimeSpan timeCounterElapsed = _timeCounter.Elapsed;
        Log.Info($"Extract Finished.TimeCost:{_timeCounter.Elapsed:mm\\mss\\s}");
    }
}