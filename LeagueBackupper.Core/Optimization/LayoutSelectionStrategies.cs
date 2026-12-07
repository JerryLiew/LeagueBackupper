namespace LeagueBackupper.Core.Optimization;

public sealed class BalancedLayoutSelector : ILayoutSelectionStrategy
{
    public string Id => "balanced";
    public LayoutSelection Select(LayoutAnalysisResult analysis, SelectionSettings settings)
    {
        settings.Validate();
        var baseline = analysis.Baseline.ToDictionary(m => (m.Version, m.BudgetGiB));
        if (baseline.Count == 0) throw new InvalidDataException("No baseline metrics.");
        if (settings.VersionWeights.Keys.Any(v => !baseline.Keys.Any(k => k.Version == v)) ||
            settings.BudgetWeights.Keys.Any(b => !baseline.Keys.Any(k => k.BudgetGiB == b)))
            throw new ArgumentException("Scoring weights reference unknown versions/budgets.");
        var scores = new List<CandidateScore>();
        foreach (var candidate in analysis.Candidates)
        {
            double weighted = 0, weights = 0, worstRanges = 0, worstRead = 0;
            if (candidate.Metrics.Count != baseline.Count || candidate.Metrics.Select(m => (m.Version, m.BudgetGiB)).Distinct().Count() != baseline.Count)
                throw new InvalidDataException("Candidate metric coverage mismatch.");
            foreach (var metric in candidate.Metrics)
            {
                if (!baseline.TryGetValue((metric.Version, metric.BudgetGiB), out var original) ||
                    metric.RequiredBytes != original.RequiredBytes || metric.Batches != original.Batches)
                    throw new InvalidDataException("Candidate workload differs from baseline.");
                static double Ratio(long current, long previous)
                {
                    if (current < 0 || previous < 0) throw new InvalidDataException("Negative metrics.");
                    return previous == 0 ? current == 0 ? 1 : double.PositiveInfinity : (double)current / previous;
                }
                double ranges = Ratio(metric.MergedRanges, original.MergedRanges);
                double read = Ratio(metric.ReadBytes, original.ReadBytes);
                double visits = Ratio(metric.ContainerVisits, original.ContainerVisits);
                worstRanges = Math.Max(worstRanges, ranges); worstRead = Math.Max(worstRead, read);
                double weight = settings.VersionWeights.GetValueOrDefault(metric.Version, 1) * settings.BudgetWeights.GetValueOrDefault(metric.BudgetGiB, 1);
                double value = 0;
                if (settings.RangeWeight > 0) value += settings.RangeWeight * ranges;
                if (settings.ReadBytesWeight > 0) value += settings.ReadBytesWeight * read;
                if (settings.ContainerVisitsWeight > 0) value += settings.ContainerVisitsWeight * visits;
                weighted += weight * value;
                weights += weight * (settings.RangeWeight + settings.ReadBytesWeight + settings.ContainerVisitsWeight);
            }
            double score = weighted / weights;
            bool eligible = double.IsFinite(score) && double.IsFinite(worstRanges) && double.IsFinite(worstRead) &&
                worstRanges <= settings.MaxRangeRatio && worstRead <= settings.MaxReadRatio;
            // JSON must remain finite even for zero-baseline rejection cases.
            scores.Add(new(candidate.Id, double.IsFinite(score) ? score : double.MaxValue, eligible,
                double.IsFinite(worstRanges) ? worstRanges : double.MaxValue,
                double.IsFinite(worstRead) ? worstRead : double.MaxValue,
                eligible ? "Within per-workload regression limits." : "Rejected by score/coverage regression limits."));
        }
        var best = scores.Where(s => s.Eligible).OrderBy(s => s.Score).ThenBy(s => s.Id, StringComparer.Ordinal).FirstOrDefault()
            ?? throw new InvalidOperationException("No layout passes selection safeguards. Inspect analysis; change settings in a NEW workspace or explicitly review a manual choice.");
        var selected = analysis.Candidates.Single(c => c.Id == best.Id);
        return new(selected.Id, selected.Sha256, Id, "Lowest weighted normalized simulated cost; not a real-world speed guarantee.", scores);
    }
}

/// <summary>Deterministic alternative suitable for experimentation/registration.</summary>
public sealed class MinimumRangesSelector : ILayoutSelectionStrategy
{
    public string Id => "minimum-ranges";
    public LayoutSelection Select(LayoutAnalysisResult analysis, SelectionSettings settings)
    {
        var copy = new SelectionSettings
        {
            RangeWeight = 1, ReadBytesWeight = 0, ContainerVisitsWeight = 0,
            MaxRangeRatio = settings.MaxRangeRatio, MaxReadRatio = settings.MaxReadRatio,
            VersionWeights = settings.VersionWeights, BudgetWeights = settings.BudgetWeights
        };
        return new BalancedLayoutSelector().Select(analysis, copy) with { Selector = Id };
    }
}