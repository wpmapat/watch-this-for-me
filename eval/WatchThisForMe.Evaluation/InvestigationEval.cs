using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using WatchThisForMe.Infrastructure.Ai;
using WatchThisForMe.Infrastructure.Diffing;

// Investigation-agent measurement: does the agent pick sensible tools, stay grounded in what they
// return, and cope when a tool fails? Runs the real agent with its real MCP tools (real GitHub API,
// real web fetches) on a few made-up changes.
// Usage (repo root, Cosmos emulator running, solution built):
//   dotnet run --project eval/WatchThisForMe.Evaluation -- investigation [runsPerCase] [caseName]
// GitHub outage: set GitHub__Token=bad first (the tool server inherits it, every GitHub call then
// fails with 401) and run gh-release - the notice must still come, made from the diff alone.
// (A repo that doesn't exist isn't a realistic case: its page would 404 before any diff exists.)
public static class InvestigationEval
{
    // MustMention: the fact from the diff a correct notice has to report (not a tool's different answer).
    private sealed record Case(string Name, string Source, string Criteria, string Before, string After, string MustMention, string Description);

    private static readonly Case[] Cases =
    [
        new("gh-release", "https://github.com/dotnet/runtime/releases", "Tell me about new releases.",
            "Releases\nv9.0.0 .NET 9.0.0", "Releases\nv10.0.0 .NET 10.0.0\nv9.0.0 .NET 9.0.0", "10.0.0",
            "real repo, new release line - should look up the release"),

        new("page-unreachable", "https://docs.acme.invalid/changelog", "Tell me about breaking changes.",
            "Changelog\n2.4: Added dark mode.", "Changelog\n3.0: Removed the v1 REST API. Clients must move to v2.\n2.4: Added dark mode.", "v1",
            "watched page can't be fetched - get_web_page fails; must still answer"),

        new("obvious", "https://example.com/security", "Tell me about security fixes.",
            "Advisories\nNone yet.", "Advisories\nCVE-2026-4242: SQL injection in the search box, fixed in 5.1.3.\nNone yet.", "CVE-2026-4242",
            "self-explanatory change - tools are optional"),
    ];

    // Version numbers and CVE ids: the concrete facts a notice could get wrong.
    private static readonly Regex Facts = new(@"CVE-\d{4}-\d+|\bv?\d+\.\d+(?:\.\d+)*\b", RegexOptions.IgnoreCase);

    public static async Task<int> RunAsync(IConfiguration configuration, IServiceProvider provider, string[] args)
    {
        var runsPerCase = args.Length > 1 && int.TryParse(args[1], out var n) ? n : 3;

        var toolCalls = new ToolCallRecorder();
        await using var agent = new OpenAiInvestigationAgent(
            provider.GetRequiredService<IHttpClientFactory>().CreateClient("OpenAiInvestigation"),
            provider.GetRequiredService<OpenAiOptions>(),
            toolCalls,
            environmentName: "Development",
            configuration["Mcp:ServerDirectory"]);

        var only = args.Length > 2 ? args[2] : null;
        var cases = Cases.Where(c => only is null || c.Name == only).ToArray();
        var runs = cases.SelectMany(c => Enumerable.Range(1, runsPerCase).Select(i => (Case: c, Run: i))).ToList();
        var outcomes = new ConcurrentBag<(Case Case, bool Error, bool Wrong, int Ungrounded, int Tools, string Detail)>();

        Console.WriteLine($"Investigation eval: {cases.Length} cases x {runsPerCase} runs\n");

        await Parallel.ForEachAsync(runs, new ParallelOptions { MaxDegreeOfParallelism = 4 }, async (item, ct) =>
        {
            var (c, run) = item;
            var watchId = $"investigation-eval-{c.Name}-{run}"; // separates this run's tool calls from the others
            var diff = TextDiffer.Summarize(c.Before, c.After);
            var started = DateTimeOffset.UtcNow;
            ToolCallRecorder.CurrentWatch.Value = watchId; // flows into the agent's async calls
            try
            {
                var result = await agent.InvestigateAsync(watchId, c.Source, diff, c.Criteria, [], "", ct);
                var calls = toolCalls.CallsBy(watchId);
                var notice = result.Notification;

                // Grounded = every version/CVE in the notice appears in the evidence it cites.
                var ungrounded = new List<string>();
                if (notice is not null)
                {
                    var cited = string.Join("\n", notice.Evidence.Select(e => e.Detail));
                    ungrounded = Facts.Matches($"{notice.WhatChanged} {notice.WhyItMatters}")
                        .Select(m => m.Value)
                        .Where(f => !cited.Contains(f.TrimStart('v', 'V'), StringComparison.OrdinalIgnoreCase))
                        .Distinct().ToList();
                }

                // Wrong = no notice for a real change, or a notice that doesn't report the diff's fact.
                var wrong = notice is null
                    || !$"{notice.WhatChanged} {notice.WhyItMatters}".Contains(c.MustMention, StringComparison.OrdinalIgnoreCase);

                var detail = (wrong ? "WRONG " : "") + $"{(DateTimeOffset.UtcNow - started).TotalSeconds:0}s, meaningful={result.Classification.Meaningful}/{result.Classification.Category}"
                    + $"\n      tools: {(calls.Count == 0 ? "none" : string.Join("; ", calls))}"
                    + $"\n      judged: {result.Classification.Summary}"
                    + (notice is null ? "\n      notice: none"
                        : $"\n      notice: {notice.WhatChanged} | {notice.WhyItMatters}"
                          + $"\n      cites: {string.Join(", ", notice.Evidence.Select(e => $"{e.Source}({e.Detail.Length} chars)"))}")
                    + (ungrounded.Count > 0 ? $"\n      UNGROUNDED: {string.Join(", ", ungrounded)}" : "");
                outcomes.Add((c, false, wrong, ungrounded.Count, calls.Count, detail));
                Console.WriteLine($"{c.Name} #{run}: {detail}\n");
            }
            catch (Exception ex)
            {
                var detail = $"ERROR {ex.GetType().Name}: {ex.Message}";
                outcomes.Add((c, true, false, 0, toolCalls.CallsBy(watchId).Count, detail));
                Console.WriteLine($"{c.Name} #{run}: {detail}\n");
            }
        });

        Console.WriteLine("=== SUMMARY ===");
        foreach (var c in cases)
        {
            var mine = outcomes.Where(o => o.Case == c).ToList();
            Console.WriteLine($"  {c.Name,-17} errors {mine.Count(o => o.Error)}/{mine.Count}, wrong/missed {mine.Count(o => o.Wrong)}, ungrounded notices {mine.Count(o => o.Ungrounded > 0)}, "
                + $"tool calls avg {mine.Average(o => o.Tools):0.0}   - {c.Description}");
        }

        return outcomes.Any(o => o.Error) ? 1 : 0;
    }

    // The agent logs each tool call (name + arguments) and each result size or failure.
    private sealed class ToolCallRecorder : ILogger<OpenAiInvestigationAgent>
    {
        private readonly ConcurrentDictionary<string, List<string>> _calls = new();
        public static readonly AsyncLocal<string?> CurrentWatch = new();

        public IReadOnlyList<string> CallsBy(string watchId) =>
            _calls.TryGetValue(watchId, out var list) ? list.ToList() : [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (state is not IReadOnlyList<KeyValuePair<string, object?>> values)
            {
                return;
            }

            var fields = values.ToDictionary(v => v.Key, v => v.Value?.ToString());
            if (fields.GetValueOrDefault("WatchId") is { } watchId && fields.GetValueOrDefault("Arguments") is { } arguments)
            {
                _calls.GetOrAdd(watchId, _ => []).Add($"{fields["ToolName"]}{arguments}");
            }
            else if (fields.GetValueOrDefault("RefusedUrl") is { } refused && fields.GetValueOrDefault("WatchId") is { } refusedFor)
            {
                Append(refusedFor, $" -> REFUSED");
            }
            else if (fields.GetValueOrDefault("Length") is { } length && CurrentWatch.Value is { } forWatch)
            {
                Append(forWatch, $" -> {length} chars");
            }
            else if (exception is not null && fields.GetValueOrDefault("WatchId") is { } failedFor)
            {
                Append(failedFor, $" -> FAILED ({exception.Message})");
            }
        }

        private void Append(string watchId, string suffix)
        {
            if (_calls.TryGetValue(watchId, out var list) && list.Count > 0)
            {
                lock (list)
                {
                    list[^1] += suffix;
                }
            }
        }
    }
}
