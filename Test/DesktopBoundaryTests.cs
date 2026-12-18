using LeagueBackupper.UI;

namespace Test;

[TestClass]
public class DesktopBoundaryTests
{
    [TestMethod]
    public void PreferencesRoundTripWithoutTouchingRepositories()
    {
        var dir = Directory.CreateTempSubdirectory("lb-settings-");
        string file = Path.Combine(dir.FullName, "settings.xml");
        string path = Path.Combine(dir.FullName, "仓库 & test");
        try
        {
            var settings = new DesktopSettings { Current = path, Repositories = [path, path], Expert = true,
                CacheGiB = 12, Language = "en-US", Releases = [new() { Version = "1", Date = "2024-02-29" }] };
            settings.Save(file);
            settings.Save(file);
            var read = DesktopSettings.Load(file);
            Assert.AreEqual(path, read.Current);
            Assert.AreEqual(1, read.Repositories.Count);
            Assert.AreEqual(12, read.CacheGiB);
            Assert.IsTrue(read.Expert);
            Assert.AreEqual("en-US", read.Language);
            Assert.AreEqual("2024-02-29", read.Releases.Single().Date);
            read.Repositories.Clear();
            read.Save(file);
            Assert.AreEqual("", DesktopSettings.Load(file).Current);
            Assert.IsFalse(Path.Exists(path));
            File.WriteAllText(file, "<!DOCTYPE settings><DesktopSettings/>");
            Assert.ThrowsException<InvalidOperationException>(() => DesktopSettings.Load(file));
        }
        finally { File.Delete(file); dir.Delete(); }
    }

    [TestMethod]
    public void HistoryOrdersNumbersAndKeepsUnknownDatesLast()
    {
        var first = new VersionRow("14.9", 1, DateTimeOffset.UnixEpoch, false, null, "", "", "");
        var second = first with { Id = "14.10", Import = 0, Backup = null, Release = new DateOnly(2024, 1, 2) };
        VersionRow[] rows = [first, second];
        Assert.AreEqual(second, VersionRow.Sort(rows, 1, false)[0]);
        Assert.AreEqual(first, VersionRow.Sort(rows, 2, true)[0]);
        Assert.AreEqual(second, VersionRow.Sort(rows, 3, false)[0]);
        Assert.AreEqual(second, VersionRow.Sort(rows, 3, true)[0]);
        Assert.AreEqual(first, VersionRow.Sort(rows, 0, false)[0]);
    }
    [TestMethod]
    public async Task MissingExtensionNeverRequestsConsentOrReadsRepository()
    {
        Assert.IsFalse(PaidExtension.Included);
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() =>
            PaidExtension.RequestAsync("", _ => throw new AssertFailedException("Unexpected consent request")));
    }

    [TestMethod]
    public void RejectsRelativePathsAndUnregisteredOrUnsafeVersions()
    {
        Assert.ThrowsException<ArgumentException>(() => RepositoryActions.Absolute("relative"));
        var repo = Directory.CreateTempSubdirectory("lb-ui-");
        string info = Path.Combine(repo.FullName, "info.json");
        try
        {
            File.WriteAllText(info, """{"Version":"2.0.0.0","PatchVersions":["../bad"]}""");
            Assert.ThrowsException<InvalidDataException>(() => RepositoryActions.Open(repo.FullName));
            File.WriteAllText(info, """{"Version":"2.0.0.0","PatchVersions":["a","b"]}""");
            CollectionAssert.AreEqual(new[] { "a", "b" }, RepositoryActions.Open(repo.FullName).PatchVersions);
            Assert.ThrowsException<InvalidDataException>(() => RepositoryActions.Extract(repo.FullName, "c", 0, null));
            Assert.ThrowsException<IOException>(() => RepositoryActions.Extract(repo.FullName, "a", 0, Path.Combine(repo.FullName, "out")));
        }
        finally { File.Delete(info); repo.Delete(); }
    }
}