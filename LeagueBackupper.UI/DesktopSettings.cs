using System.Globalization;
using System.Xml;
using System.Xml.Serialization;
using LeagueBackupper.Core;

namespace LeagueBackupper.UI;

public sealed class DesktopSettings
{
    public string Language { get; set; } = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh" ? "zh-CN" : "en-US";
    public bool CheckUpdatesOnStartup { get; set; } = true;
    public bool Expert { get; set; }
    public int CacheGiB { get; set; } = 4;
    public int Sort { get; set; }
    public bool Ascending { get; set; }
    public string Game { get; set; } = "";
    public string Current { get; set; } = "";
    public List<string> Repositories { get; set; } = [];
    public List<ReleaseDate> Releases { get; set; } = [];

    // Release annotations belong to a client version, not a particular copy of a repository.
    public sealed class ReleaseDate
    {
        [XmlAttribute] public string Version { get; set; } = "";
        [XmlAttribute] public string Date { get; set; } = "";
    }

    private static readonly XmlSerializer Serializer = new(typeof(DesktopSettings));
    public static DesktopSettings Load(string file)
    {
        if (!File.Exists(file)) return new();
        using var reader = XmlReader.Create(file, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 4_194_304
        });
        var settings = (DesktopSettings?)Serializer.Deserialize(reader) ?? throw new InvalidDataException();
        settings.Repositories = settings.Repositories.Select(RepositoryActions.Absolute).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        settings.Current = settings.Repositories.FirstOrDefault(p => string.Equals(p, settings.Current, StringComparison.OrdinalIgnoreCase)) ?? "";
        if (settings.CacheGiB is < 0 or > 64) settings.CacheGiB = 4;
        if (settings.Sort is < 0 or > 3) settings.Sort = 0;
        return settings;
    }

    public void Save(string file)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        string temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                Serializer.Serialize(stream, this);
            File.Move(temp, file, true);
        }
        finally { File.Delete(temp); }
    }
}

internal sealed record VersionRow(string Id, int Import, DateTimeOffset? Backup, bool Estimated,
    DateOnly? Release, string Original, string Added, string Dependencies)
{
    public string BackupText => Backup == null ? "—" : (Estimated ? "≈ " : "") + Backup.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
    public string ReleaseText => Release?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "—";

    public static DateTimeOffset? Time(string path, RepoInfo info, string version, out bool estimated)
    {
        estimated = false;
        if (info.BackupTimesUtc != null && info.BackupTimesUtc.TryGetValue(version, out var time)) return time;
        var file = new FileInfo(Path.Combine(path, "patches", version + ".json"));
        estimated = file.Exists;
        return estimated ? new DateTimeOffset(file.LastWriteTimeUtc) : null;
    }

    public static VersionRow[] Sort(IEnumerable<VersionRow> rows, int field, bool ascending)
    {
        var versions = StringComparer.Create(CultureInfo.InvariantCulture, CompareOptions.NumericOrdering | CompareOptions.IgnoreCase);
        return rows.OrderBy(r => field == 2 && r.Backup == null || field == 3 && r.Release == null)
            .ThenBy(r => r, Comparer<VersionRow>.Create((a, b) =>
            {
                if (!ascending) (a, b) = (b, a);
                return field switch
                {
                    1 => versions.Compare(a.Id, b.Id),
                    2 => Nullable.Compare(a.Backup, b.Backup),
                    3 => Nullable.Compare(a.Release, b.Release),
                    _ => a.Import.CompareTo(b.Import)
                };
            })).ThenByDescending(r => r.Import).ToArray();
    }
}