using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using WatchThisForMe.Infrastructure.Ai;
using Xunit;

namespace WatchThisForMe.Tests;

// The investigation agent with its real MCP tool server (a subprocess, like McpServerTests - needs
// the Cosmos emulator), but with OpenAI replaced by a script: each test decides which tool "the AI"
// calls, then checks what the agent did with it. Live behavior is measured by the investigation eval.
public class InvestigationAgentTests
{
    private const string Unreachable = "https://docs.acme.invalid/changelog"; // .invalid never resolves

    private static string CallsTool(string name, object arguments) => JsonSerializer.Serialize(new
    {
        id = "resp-tool",
        output = new[] { new { type = "function_call", call_id = "call-1", name, arguments = JsonSerializer.Serialize(arguments) } }
    });

    private static string Answers(object result) => JsonSerializer.Serialize(new
    {
        id = "resp-answer",
        output = new[] { new { type = "message", content = new[] { new { type = "output_text", text = JsonSerializer.Serialize(result) } } } }
    });

    private static readonly string NotMeaningful = Answers(new { meaningful = false, category = "cosmetic", confidence = 0.8, summary = "Nothing new." });

    private static OpenAiInvestigationAgent CreateAgent(ScriptedOpenAi openAi) => new(
        new HttpClient(openAi) { BaseAddress = new Uri("https://openai.test/") },
        new OpenAiOptions { ApiKey = "test" },
        NullLogger<OpenAiInvestigationAgent>.Instance,
        "Development");

    private static Task Investigate(OpenAiInvestigationAgent agent) =>
        agent.InvestigateAsync("watch-1", Unreachable, "+ 3.0: Removed the v1 API.", "Breaking changes", [], "");

    [Fact]
    public async Task Agent_IsNotOffered_GetPreviousObservation()
    {
        var openAi = new ScriptedOpenAi(NotMeaningful);
        await using var agent = CreateAgent(openAi);

        await Investigate(agent);

        var offered = openAi.Requests[0].GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToList();
        Assert.Contains("get_web_page", offered);
        Assert.Contains("get_github_release", offered);
        Assert.DoesNotContain("get_previous_observation", offered); // would only hand back the change being judged
        Assert.DoesNotContain("save_observation", offered);         // not read-only
    }

    [Fact]
    public async Task FailingTool_IsLabelledAsAFailure_NotPassedOffAsPageText()
    {
        var openAi = new ScriptedOpenAi(CallsTool("get_web_page", new { url = Unreachable }), NotMeaningful);
        await using var agent = CreateAgent(openAi);

        await Investigate(agent);

        Assert.Contains("Tool call failed", ToolOutputSentBack(openAi));
    }

    [Fact]
    public async Task HiddenTool_IsRefused_EvenIfTheAiCallsItAnyway()
    {
        var openAi = new ScriptedOpenAi(CallsTool("get_previous_observation", new { watchId = "watch-1" }), NotMeaningful);
        await using var agent = CreateAgent(openAi);

        await Investigate(agent);

        Assert.Contains("isn't available during an investigation", ToolOutputSentBack(openAi));
    }

    [Fact]
    public async Task DeadToolServer_IsReplaced_OnTheNextInvestigation()
    {
        var openAi = new ScriptedOpenAi(NotMeaningful, NotMeaningful);
        await using var agent = CreateAgent(openAi);
        await Investigate(agent);

        // Simulate the tool server dying between investigations (live, killing the process did the same:
        // before the fix every later investigation failed with "MCP server process exited unexpectedly").
        var connection = (McpClient)typeof(OpenAiInvestigationAgent)
            .GetField("_mcpClient", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(agent)!;
        await connection.DisposeAsync();

        await Investigate(agent); // must not throw

        Assert.Equal(2, openAi.Requests.Count);
    }

    private static string ToolOutputSentBack(ScriptedOpenAi openAi) =>
        openAi.Requests[1].GetProperty("input")[0].GetProperty("output").GetString()!;

    // Plays OpenAI's Responses API: returns the scripted replies in order and keeps every request.
    private sealed class ScriptedOpenAi(params string[] replies) : HttpMessageHandler
    {
        private readonly Queue<string> _replies = new(replies);

        public List<JsonElement> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)).RootElement.Clone());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_replies.Dequeue(), Encoding.UTF8, "application/json")
            };
        }
    }
}
