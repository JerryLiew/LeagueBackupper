using System.Numerics;

namespace LeagueBackupper.Core.Layout;

public sealed class LayoutAnalysisSettings
{
    public int[] BudgetsGiB { get; set; } = [2, 4, 8];
    public int AffinityBudgetGiB { get; set; } = 4;
    public int ContainerGiB { get; set; } = 4;
    public int MergeGapKiB { get; set; } = 256;
    public int MergeGapBudgetKiB { get; set; } = 2048;
    public int ReadRangeMiB { get; set; } = 8;
    public string[] CandidateAlgorithms { get; set; } = ["historical-repacked", "first-use", "version-affinity", "batch-affinity"];

    public void Validate()
    {
        if (BudgetsGiB == null || CandidateAlgorithms == null || BudgetsGiB.Length == 0 || BudgetsGiB.Any(b => b < 1 || b > 64) || BudgetsGiB.Distinct().Count() != BudgetsGiB.Length ||
            !BudgetsGiB.Contains(AffinityBudgetGiB) || ContainerGiB < 1 || ContainerGiB > 64 || MergeGapKiB < 0 ||
            MergeGapBudgetKiB < 0 || ReadRangeMiB < 1 || ReadRangeMiB > 64 || CandidateAlgorithms.Length == 0 ||
            CandidateAlgorithms.Any(string.IsNullOrWhiteSpace) || CandidateAlgorithms.Distinct(StringComparer.Ordinal).Count() != CandidateAlgorithms.Length)
            throw new ArgumentException("Invalid layout analysis settings.");
    }
}

public sealed record LayoutChunkProfile(int Id, BigInteger Versions, long FirstUse, ulong BatchXor, ulong BatchSum);

public interface ILayoutCandidateGenerator
{
    string Id { get; }
    IEnumerable<int> Order(IReadOnlyList<LayoutChunkProfile> chunks);
}

public sealed class BuiltInLayoutGenerator(string id) : ILayoutCandidateGenerator
{
    public string Id { get; } = id;
    public IEnumerable<int> Order(IReadOnlyList<LayoutChunkProfile> chunks) => Id switch
    {
        "historical-repacked" => chunks.Select(c => c.Id),
        "first-use" => chunks.OrderBy(c => c.FirstUse).ThenBy(c => c.Id).Select(c => c.Id),
        "version-affinity" => chunks.OrderBy(c => c.Versions).ThenBy(c => c.FirstUse).ThenBy(c => c.Id).Select(c => c.Id),
        "batch-affinity" => chunks.OrderBy(c => c.Versions).ThenBy(c => c.BatchXor).ThenBy(c => c.BatchSum)
            .ThenBy(c => c.FirstUse).ThenBy(c => c.Id).Select(c => c.Id),
        _ => throw new ArgumentException($"Unknown built-in layout algorithm: {Id}")
    };
}

public static class LayoutGenerators
{
    public static IReadOnlyDictionary<string, ILayoutCandidateGenerator> Defaults() =>
        new[] { "historical-repacked", "first-use", "version-affinity", "batch-affinity" }
            .Select(id => (ILayoutCandidateGenerator)new BuiltInLayoutGenerator(id)).ToDictionary(g => g.Id, StringComparer.Ordinal);
}