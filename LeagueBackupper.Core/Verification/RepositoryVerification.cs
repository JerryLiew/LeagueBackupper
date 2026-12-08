using LeagueBackupper.Core.Pack;

namespace LeagueBackupper.Core.Verification;

public sealed record VerificationIssue(string Check, string Target, string Message);

public sealed class VerificationReport
{
    public VerificationReport(string scope, IReadOnlyList<VerificationIssue> issues,
        IReadOnlyDictionary<string, string> summary)
    {
        Scope = scope;
        Issues = issues;
        Summary = summary;
    }

    public string Scope { get; }
    public IReadOnlyList<VerificationIssue> Issues { get; }
    public IReadOnlyDictionary<string, string> Summary { get; }
    public bool Success => Issues.Count == 0;

    internal static VerificationReport Failure(string scope, string check, string target, string message) =>
        new(scope, new[] { new VerificationIssue(check, target, message) },
            new Dictionary<string, string>(StringComparer.Ordinal));
}

public static class PackIntegrityVerifier
{
    public const string CheckName = "pack";

    public static VerificationReport VerifyPath(string path, bool recursive = false,
        bool verifyPayloads = false, IProgress<string>? progress = null)
    {
        string full = Path.GetFullPath(path);
        if (File.Exists(full))
        {
            return VerifyFiles(new[] { full }, detectDuplicates: false, verifyPayloads, progress);
        }

        if (Directory.Exists(full))
        {
            return VerifyDirectory(full, recursive, verifyPayloads, progress);
        }

        return VerificationReport.Failure("pack", CheckName, full, "Path does not exist.");
    }

    public static VerificationReport VerifyDirectory(string directory, bool recursive = false,
        bool verifyPayloads = false, IProgress<string>? progress = null)
    {
        string full = Path.GetFullPath(directory);
        if (!Directory.Exists(full))
        {
            return VerificationReport.Failure("pack", CheckName, full, "Directory does not exist.");
        }

        var files = Directory
            .EnumerateFiles(full, "*.lbp", recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (files.Length == 0)
        {
            return VerificationReport.Failure("pack", CheckName, full, "No Pack files found.");
        }

        return VerifyFiles(files, detectDuplicates: true, verifyPayloads, progress);
    }

    private static VerificationReport VerifyFiles(IReadOnlyList<string> files, bool detectDuplicates,
        bool verifyPayloads, IProgress<string>? progress)
    {
        var issues = new List<VerificationIssue>();
        var owners = new Dictionary<string, string>(StringComparer.Ordinal);
        long chunks = 0;
        long bytes = 0;
        long failedFiles = 0;

        foreach (string file in files)
        {
            progress?.Report($"Verifying Pack: {file}");
            try
            {
                using var pack = new PackFile(file);
                foreach (var entry in pack.Entries)
                {
                    if (detectDuplicates && !owners.TryAdd(entry.Hash, file))
                    {
                        issues.Add(new VerificationIssue(CheckName, file,
                            $"Duplicate chunk {entry.Hash}; already present in {owners[entry.Hash]}."));
                    }

                    bytes = checked(bytes + entry.Length);
                }

                if (verifyPayloads)
                {
                    pack.VerifyPayloads();
                }
                chunks += pack.Entries.Count;
            }
            catch (Exception exception)
            {
                failedFiles++;
                issues.Add(new VerificationIssue(CheckName, file, exception.Message));
            }
        }

        var summary = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["packFiles"] = files.Count.ToString(),
            ["indexedChunks"] = chunks.ToString(),
            ["payloadBytes"] = bytes.ToString(),
            ["payloadVerification"] = verifyPayloads ? "full-md5" : "structure-only",
            ["failedFiles"] = failedFiles.ToString()
        };
        return new VerificationReport("pack", issues, summary);
    }
}

public interface IRepositoryVerificationCheck
{
    string Name { get; }
    VerificationReport Verify(string repository, IProgress<string>? progress = null);
}

public sealed class PackRepositoryVerificationCheck : IRepositoryVerificationCheck
{
    private readonly bool _verifyPayloads;

    public PackRepositoryVerificationCheck(bool verifyPayloads = false)
    {
        _verifyPayloads = verifyPayloads;
    }

    public string Name => "pack";

    public VerificationReport Verify(string repository, IProgress<string>? progress = null)
    {
        string full = Path.GetFullPath(repository);
        if (!PackRepositoryMigration.IsPack(full))
        {
            return VerificationReport.Failure("repository", Name, full, "Not a Pack repository.");
        }

        try
        {
            PackRepositoryMigration.ValidateMarker(full);
        }
        catch (Exception exception)
        {
            return VerificationReport.Failure("repository", Name, full, exception.Message);
        }

        return PackIntegrityVerifier.VerifyDirectory(Path.Combine(full, "data"), recursive: false,
            _verifyPayloads, progress);
    }
}

public sealed class RepositoryVerifier
{
    private readonly IReadOnlyList<IRepositoryVerificationCheck> _checks;

    public RepositoryVerifier(IEnumerable<IRepositoryVerificationCheck>? checks = null)
    {
        _checks = (checks ?? new IRepositoryVerificationCheck[] { new PackRepositoryVerificationCheck() }).ToArray();
    }

    public VerificationReport Verify(string repository, IProgress<string>? progress = null)
    {
        var issues = new List<VerificationIssue>();
        var summary = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var check in _checks)
        {
            progress?.Report($"Running repository check: {check.Name}");
            var report = check.Verify(repository, progress);
            issues.AddRange(report.Issues);
            foreach (var pair in report.Summary)
            {
                summary[$"{check.Name}.{pair.Key}"] = pair.Value;
            }
        }

        return new VerificationReport("repository", issues, summary);
    }
}
