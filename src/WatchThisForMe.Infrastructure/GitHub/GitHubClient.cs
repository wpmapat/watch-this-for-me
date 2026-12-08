using System.Net;
using System.Text.Json;

namespace WatchThisForMe.Infrastructure.GitHub;

public class GitHubClient(HttpClient httpClient)
{
    public Task<GitHubRelease?> GetLatestReleaseAsync(string owner, string repo, CancellationToken cancellationToken = default) =>
        GetReleaseAsync($"repos/{owner}/{repo}/releases/latest", cancellationToken);

    // One named release (e.g. "v10.0.0") - so a change can be checked against the release it
    // actually mentions, not whatever happens to be newest.
    public Task<GitHubRelease?> GetReleaseByTagAsync(string owner, string repo, string tag, CancellationToken cancellationToken = default) =>
        GetReleaseAsync($"repos/{owner}/{repo}/releases/tags/{Uri.EscapeDataString(tag)}", cancellationToken);

    private async Task<GitHubRelease?> GetReleaseAsync(string path, CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync(path, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();

        using var document = await JsonDocument.ParseAsync(
            await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
        var root = document.RootElement;

        return new GitHubRelease(
            TagName: root.GetProperty("tag_name").GetString()!,
            Name: root.GetProperty("name").GetString() ?? root.GetProperty("tag_name").GetString()!,
            Body: root.GetProperty("body").GetString() ?? string.Empty,
            PublishedAt: root.GetProperty("published_at").GetDateTimeOffset(),
            HtmlUrl: root.GetProperty("html_url").GetString()!);
    }

    public async Task<IReadOnlyList<GitHubIssue>> GetIssuesAsync(
        string owner, string repo, string state = "open", int limit = 10, CancellationToken cancellationToken = default)
    {
        // GitHub mixes pull requests into this list, and on a busy repo the newest few are often ALL
        // pull requests - asking for just `limit` items then wrongly reported "no open issues". So ask
        // for a full page (still one call), drop the pull requests, and keep the first `limit`.
        using var response = await httpClient.GetAsync($"repos/{owner}/{repo}/issues?state={state}&per_page=100", cancellationToken);
        response.EnsureSuccessStatusCode();

        using var document = await JsonDocument.ParseAsync(
            await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);

        var issues = new List<GitHubIssue>();
        foreach (var item in document.RootElement.EnumerateArray())
        {
            if (issues.Count == limit)
            {
                break;
            }

            // GitHub's issues endpoint also returns pull requests; skip those.
            if (item.TryGetProperty("pull_request", out _))
            {
                continue;
            }

            issues.Add(new GitHubIssue(
                Number: item.GetProperty("number").GetInt32(),
                Title: item.GetProperty("title").GetString()!,
                State: item.GetProperty("state").GetString()!,
                CreatedAt: item.GetProperty("created_at").GetDateTimeOffset(),
                HtmlUrl: item.GetProperty("html_url").GetString()!));
        }

        return issues;
    }
}
