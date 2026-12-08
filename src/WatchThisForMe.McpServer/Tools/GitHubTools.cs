using System.ComponentModel;
using ModelContextProtocol.Server;
using WatchThisForMe.Infrastructure.GitHub;

namespace WatchThisForMe.McpServer.Tools;

[McpServerToolType]
public sealed class GitHubTools(GitHubClient gitHubClient)
{
    [McpServerTool(Name = "get_github_release", ReadOnly = true, Destructive = false)]
    [Description("Gets one release of a GitHub repository - the one with the given tag, or the latest if no tag is given - "
        + "including its tag, release notes, and publish date.")]
    public async Task<string> GetGitHubRelease(
        [Description("The repository owner, e.g. 'dotnet'.")] string owner,
        [Description("The repository name, e.g. 'runtime'.")] string repo,
        [Description("The release tag to look up, e.g. 'v10.0.0'. Leave empty for the latest release.")] string? tag = null)
    {
        // Forgiving about tag style, which the AI can't know: projects differ on "v1.2.3" vs "1.2.3"
        // (seen live: VS Code's 1.149.1 asked for as v1.149.1), and "latest" means the latest.
        if (string.Equals(tag?.Trim(), "latest", StringComparison.OrdinalIgnoreCase))
        {
            tag = null;
        }

        var release = string.IsNullOrWhiteSpace(tag)
            ? await gitHubClient.GetLatestReleaseAsync(owner, repo)
            : await gitHubClient.GetReleaseByTagAsync(owner, repo, tag)
              ?? await gitHubClient.GetReleaseByTagAsync(owner, repo,
                  tag.StartsWith('v') || tag.StartsWith('V') ? tag[1..] : "v" + tag);
        if (release is null)
        {
            // GitHub answers "not found" alike for a missing release, repo, or private repo - say so,
            // so the agent doesn't read it as "nothing was released".
            return string.IsNullOrWhiteSpace(tag)
                ? $"GitHub found no releases for {owner}/{repo} - it may have none, or the repository may not exist or be private."
                : $"GitHub found no release tagged {tag} in {owner}/{repo} - the tag may be spelled differently, or the repository may not exist or be private.";
        }

        // Some projects (e.g. VS Code) publish only a link as the release notes. Seen live: without this
        // hint the agent spent all its tool calls on older releases instead of opening the link.
        var notesAreALink = release.Body.Length < 300 && release.Body.Contains("http", StringComparison.OrdinalIgnoreCase);
        var hint = notesAreALink
            ? "\nThe notes are only a link - open it with get_web_page to read what this release contains."
            : "";

        return $"""
            Tag: {release.TagName}
            Name: {release.Name}
            Published: {release.PublishedAt:u}
            URL: {release.HtmlUrl}
            Notes:
            {release.Body}
            """ + hint;
    }

    [McpServerTool(Name = "get_github_issues", ReadOnly = true, Destructive = false)]
    [Description("Lists issues for a GitHub repository (excludes pull requests).")]
    public async Task<string> GetGitHubIssues(
        [Description("The repository owner, e.g. 'dotnet'.")] string owner,
        [Description("The repository name, e.g. 'runtime'.")] string repo,
        [Description("Issue state to filter by: open, closed, or all. Defaults to open.")] string state = "open")
    {
        var issues = await gitHubClient.GetIssuesAsync(owner, repo, state);
        if (issues.Count == 0)
        {
            return $"No {state} issues found for {owner}/{repo}.";
        }

        return string.Join("\n", issues.Select(i => $"#{i.Number} [{i.State}] {i.Title} ({i.HtmlUrl})"));
    }
}
