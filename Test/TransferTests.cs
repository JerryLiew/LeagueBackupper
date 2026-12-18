using LeagueBackupper.Core;
using LeagueBackupper.UI;

namespace Test;

[TestClass]
public class TransferTests
{
    [TestMethod]
    public void StopBeforePublicationKeepsOldVersionAndRemovesOnlyOwnedFiles()
    {
        var root = Directory.CreateTempSubdirectory("lb-transfer-");
        try
        {
            var game = root.CreateSubdirectory("Game").FullName;
            var repo = root.CreateSubdirectory("repo").FullName;
            string client = Path.Combine(game, "League of Legends.exe");
            File.Copy(typeof(RepoInfo).Assembly.Location, client);
            File.WriteAllBytes(Path.Combine(game, "empty"), []);
            var sample = new byte[1024 * 1024];
            new Random(42).NextBytes(sample);
            File.WriteAllBytes(Path.Combine(game, "sample"), sample);
            File.WriteAllBytes(Path.Combine(game, "duplicate"), sample);
            var first = new TransferSession();
            var progress = new List<TransferProgress>();
            first.ProgressChanged += e =>
            {
                progress.Add(e);
                if (e.Phase == TransferPhase.Publishing) Assert.IsFalse(first.TryStop());
            };
            RepositoryActions.Backup(game, repo, first);
            Assert.AreEqual(TransferPhase.Completed, progress.Last().Phase);
            Assert.AreEqual(4, progress.Last().Files);
            Assert.AreEqual(2 * sample.Length + new FileInfo(client).Length, progress.Last().Bytes);
            Assert.AreEqual(progress.Last().Bytes, progress.Last().TotalBytes);
            Assert.IsTrue(progress.Last().BytesPerSecond > 0);
            var old = RepositoryActions.Open(repo).PatchVersions!.Single();
            var before = File.ReadAllBytes(Path.Combine(repo, "info.json"));
            string sentinel = Path.Combine(repo, "data", "other.lbp.incomplete-old");
            File.WriteAllText(sentinel, "preserve");
            File.Copy(typeof(TestMethodAttribute).Assembly.Location, client, true);
            File.WriteAllText(Path.Combine(game, "new.txt"), "new data");
            var stop = StopAfterFiles(TransferPhase.BackingUp);
            Assert.ThrowsException<OperationCanceledException>(() => RepositoryActions.Backup(game, repo, stop));
            CollectionAssert.AreEqual(before, File.ReadAllBytes(Path.Combine(repo, "info.json")));
            CollectionAssert.AreEqual(new[] { sentinel }, Directory.GetFiles(Path.Combine(repo, "data"), "*.incomplete-*"));
            Assert.AreEqual(1, Directory.GetFiles(Path.Combine(repo, "data"), "*.lbp").Length);
            string output = Path.Combine(root.FullName, "restored");
            foreach (int cache in new[] { 0, 1 })
            {
                var cancel = StopAfterFiles(TransferPhase.Restoring);
                Assert.ThrowsException<OperationCanceledException>(() => RepositoryActions.Extract(repo, old, cache, output, cancel));
                Assert.IsFalse(Path.Exists(output));
                Assert.AreEqual(0, root.GetDirectories(".lb-restore-*").Length);
            }
            RepositoryActions.Extract(repo, old, 0, null, new TransferSession());
            RepositoryActions.Extract(repo, old, 1, output, new TransferSession());
            CollectionAssert.AreEqual(sample, File.ReadAllBytes(Path.Combine(output, "sample")));
            CollectionAssert.AreEqual(File.ReadAllBytes(typeof(RepoInfo).Assembly.Location), File.ReadAllBytes(Path.Combine(output, "League of Legends.exe")));
            RepositoryActions.Backup(game, repo, new TransferSession());
            Assert.AreEqual(2, RepositoryActions.Open(repo).PatchVersions!.Count);
        }
        finally { root.Delete(true); }
    }

    private static TransferSession StopAfterFiles(TransferPhase phase)
    {
        var session = new TransferSession();
        session.ProgressChanged += e =>
        {
            if (e.Phase == phase && e.Files == e.TotalFiles) Assert.IsTrue(session.TryStop());
        };
        return session;
    }
}