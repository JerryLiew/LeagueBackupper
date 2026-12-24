using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LeagueBackupper.UI;

internal sealed class UpdateChecker(HttpClient client)
{
    internal const string Repository = "https://github.com/JerryLiew/LeagueBackupper";
    private const string Endpoint = "https://api.github.com/repos/JerryLiew/LeagueBackupper/releases/latest";
    internal static UpdateChecker Default { get; } = new(new HttpClient(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseCookies = false
    }) { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 1024 * 1024 });

    internal async Task<string?> CheckAsync(string current, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Endpoint);
        request.Headers.UserAgent.ParseAdd("LeagueBackupper.UI");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await client.SendAsync(request, token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false));
        var release = json.RootElement;
        if (release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean()) return null;
        string tag = release.GetProperty("tag_name").GetString() ?? throw new InvalidDataException();
        // Never follow a server-supplied download URL. Only validated stable tags form release links.
        if (tag.Length > 40 || !Regex.IsMatch(tag, @"\A[vV]?[0-9]+\.[0-9]+\.[0-9]+\z") ||
            !Version.TryParse(tag.TrimStart('v', 'V'), out var latest)) throw new InvalidDataException();
        var parts = current.Split('+', 2)[0].Split('-', 2);
        if (!Version.TryParse(parts[0], out var installed)) throw new InvalidDataException();
        return latest > installed || (latest == installed && parts.Length == 2) ? tag : null;
    }
}