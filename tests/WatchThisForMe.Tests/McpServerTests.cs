using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using WatchThisForMe.Infrastructure.Ai;
using Xunit;

namespace WatchThisForMe.Tests;

// Requires the Cosmos DB Emulator to be running locally (https://localhost:8081),
// and spawns the built WatchThisForMe.McpServer as a real subprocess over stdio.
public class McpServerTests
{
    private static async Task<McpClient> ConnectAsync()
    {
        // Same launch logic as the real investigation agent; Development so it uses the emulator settings.
        var transport = new StdioClientTransport(McpServerLocator.CreateTransportOptions("Development"));
        return await McpClient.CreateAsync(transport, McpServerLocator.ClientOptions);
    }

    [Fact]
    public async Task Server_ExposesExpectedTools()
    {
        var client = await ConnectAsync();
        var tools = await client.ListToolsAsync();

        var toolNames = tools.Select(t => t.Name).ToList();
        Assert.Contains("get_web_page", toolNames);
        Assert.Contains("get_previous_observation", toolNames);
        Assert.Contains("save_observation", toolNames);
        Assert.Contains("get_github_release", toolNames);
        Assert.Contains("get_github_issues", toolNames);
    }

    [Fact]
    public async Task GetWebPage_ReturnsNormalizedContent()
    {
        var client = await ConnectAsync();

        var result = await client.CallToolAsync(
            "get_web_page",
            new Dictionary<string, object?> { ["url"] = "https://example.com" });

        var text = result.Content.OfType<TextContentBlock>().First().Text;
        Assert.Contains("Example Domain", text);
    }

    [Fact]
    public async Task SaveObservation_ThenGetPreviousObservation_RoundTrips()
    {
        var client = await ConnectAsync();
        var watchId = Guid.NewGuid().ToString();

        try
        {
            var saveResult = await client.CallToolAsync(
                "save_observation",
                new Dictionary<string, object?> { ["watchId"] = watchId, ["content"] = "Some fetched page content." });

            var saveText = saveResult.Content.OfType<TextContentBlock>().First().Text;
            Assert.Contains(watchId, saveText);

            var getResult = await client.CallToolAsync(
                "get_previous_observation",
                new Dictionary<string, object?> { ["watchId"] = watchId });

            var getText = getResult.Content.OfType<TextContentBlock>().First().Text;
            Assert.Contains("Changed: True", getText);
        }
        finally
        {
            // No delete tool yet - this leaves one throwaway observation in the emulator,
            // which is harmless and will be pruned by the normal 10-per-watch cap over time.
        }
    }

    [Fact]
    public async Task GetGithubRelease_ReturnsLatestReleaseInfo()
    {
        var client = await ConnectAsync();

        var result = await client.CallToolAsync(
            "get_github_release",
            new Dictionary<string, object?> { ["owner"] = "dotnet", ["repo"] = "runtime" });

        var text = result.Content.OfType<TextContentBlock>().First().Text;
        Assert.Contains("Tag:", text);
        Assert.Contains("github.com/dotnet/runtime", text);
    }

    // VS Code tags have no "v" and its notes are just a link - both tripped the agent up live.
    [Fact]
    public async Task GetGithubRelease_ByTag_ToleratesAVPrefix_AndPointsAtLinkOnlyNotes()
    {
        var client = await ConnectAsync();

        var result = await client.CallToolAsync(
            "get_github_release",
            new Dictionary<string, object?> { ["owner"] = "microsoft", ["repo"] = "vscode", ["tag"] = "v1.149.1" });

        var text = result.Content.OfType<TextContentBlock>().First().Text;
        Assert.Contains("Tag: 1.149.1", text);
        Assert.Contains("open it with get_web_page", text);
    }

    [Fact]
    public async Task GetGithubRelease_ForMissingRepo_DoesNotClaimThereWereNoReleases()
    {
        var client = await ConnectAsync();

        var result = await client.CallToolAsync(
            "get_github_release",
            new Dictionary<string, object?> { ["owner"] = "wpmapat", ["repo"] = "no-such-repo-for-tests" });

        var text = result.Content.OfType<TextContentBlock>().First().Text;
        Assert.Contains("may not exist", text);
    }

    [Fact]
    public async Task GetGithubIssues_ReturnsIssueList()
    {
        var client = await ConnectAsync();

        var result = await client.CallToolAsync(
            "get_github_issues",
            new Dictionary<string, object?> { ["owner"] = "dotnet", ["repo"] = "runtime", ["state"] = "open" });

        var text = result.Content.OfType<TextContentBlock>().First().Text;
        Assert.Contains("github.com/dotnet/runtime/issues", text);
    }
}
