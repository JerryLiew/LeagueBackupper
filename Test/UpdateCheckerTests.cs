using System.Net;
using LeagueBackupper.UI;

namespace Test;

[TestClass]
public class UpdateCheckerTests
{
    private sealed class Reply(string body, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.AreEqual("https://api.github.com/repos/JerryLiew/LeagueBackupper/releases/latest", request.RequestUri!.AbsoluteUri);
            Assert.AreEqual(HttpMethod.Get, request.Method);
            Assert.IsNull(request.Content);
            Assert.IsTrue(request.Headers.UserAgent.Any());
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }

    [DataTestMethod]
    [DataRow("2.9.0", "v2.10.0", true)]
    [DataRow("2.0.0+build", "v2.0.0", false)]
    [DataRow("2.0.0-rc.1", "2.0.0", true)]
    [DataRow("2.0.0", "v1.3.2", false)]
    public async Task ComparesStableTags(string installed, string tag, bool newer)
    {
        using var client = new HttpClient(new Reply($$"""{"tag_name":"{{tag}}","draft":false,"prerelease":false}"""));
        Assert.AreEqual(newer ? tag : null, await new UpdateChecker(client).CheckAsync(installed, default));
    }

    [TestMethod]
    public async Task IgnoresDraftsAndPreviewsAndRejectsBadResponses()
    {
        foreach (var flags in new[] { "\"draft\":true", "\"draft\":false,\"prerelease\":true" })
        {
            using var client = new HttpClient(new Reply("{" + flags + ",\"tag_name\":\"v9.0.0\"}"));
            Assert.IsNull(await new UpdateChecker(client).CheckAsync("2.0.0", default));
        }
        using var invalid = new HttpClient(new Reply("""{"draft":false,"prerelease":false,"tag_name":"v9.0.0/../bad"}"""));
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() => new UpdateChecker(invalid).CheckAsync("2.0.0", default));
        using var offline = new HttpClient(new Reply("", HttpStatusCode.ServiceUnavailable));
        await Assert.ThrowsExceptionAsync<HttpRequestException>(() => new UpdateChecker(offline).CheckAsync("2.0.0", default));
    }

    [TestMethod]
    public void OldSettingsOptInByDefaultAndOptOutPersists()
    {
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, "<DesktopSettings />");
            var settings = DesktopSettings.Load(file);
            Assert.IsTrue(settings.CheckUpdatesOnStartup);
            settings.CheckUpdatesOnStartup = false;
            settings.Save(file);
            Assert.IsFalse(DesktopSettings.Load(file).CheckUpdatesOnStartup);
        }
        finally { File.Delete(file); }
    }
}