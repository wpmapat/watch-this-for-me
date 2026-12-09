using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using WatchThisForMe.Core.Observations;
using WatchThisForMe.Infrastructure.Ai;
using WatchThisForMe.Infrastructure.Diffing;
using WatchThisForMe.Infrastructure.Sources;

// Correctness measurement (TESTING.md row 3): is the quick check's verdict right, and does its summary
// name the new release and only it? Unlike the dataset, each case is a real page before and after,
// run through the app's own cleanup and comparison - so the AI sees exactly the diff it would see live
// (a redesign's diff depends on that code). Each case runs several times: right once isn't right.
// Usage (repo root, solution built):
//   dotnet run --project eval/WatchThisForMe.Evaluation -- correctness [runsPerCase] [caseName]
public static class CorrectnessEval
{
    // MustMention: the version a correct summary of a real change has to name (null when it must not alert).
    private sealed record Case(string Name, string Criteria, string Before, string After, bool Expected, string? MustMention, string Description);

    private const string Criteria = "New releases, security fixes or breaking changes";

    private static readonly string[] TwoReleases =
    [
        "v1.1: Faster startup and a new settings page.",
        "v1.0: Initial release with core features.",
    ];

    private const string SecurityRelease = "v1.2: Security fix for a token leak in the login flow.";

    // The fake site's two layouts (tests/scenarios/fake_release_site.py), so these match Scenario 8.
    private static string Plain(IEnumerable<string> releases, string extra = "") =>
        $"<html><body><h1>Product release notes</h1>{extra}{string.Concat(releases.Select(r => Split(r) is var (t, n) ? $"<h2>{t}</h2><p>{n}</p>" : ""))}</body></html>";

    private static string Redesigned(IEnumerable<string> releases) =>
        "<html><body><header><nav><a>Home</a> <a>Docs</a> <a>Blog</a> <a>Community</a></nav></header><main><h1>What's new</h1>"
        + "<p>Every release, all in one place. Subscribe to our newsletter!</p><table><tr><th>Version</th><th>Highlights</th></tr>"
        + string.Concat(releases.Select(r => Split(r) is var (t, n) ? $"<tr><td>{t}</td><td>{n}</td></tr>" : ""))
        + "</table></main><footer>Example Corp - Privacy - Terms</footer></body></html>";

    private static (string Title, string Notes) Split(string release)
    {
        var i = release.IndexOf(':');
        return i < 0 ? (release.Trim(), "") : (release[..i].Trim(), release[(i + 1)..].Trim());
    }

    private static readonly string[] OldHistory = Enumerable.Range(0, 300)
        .Select(i => $"v0.{i / 20}.{i % 20}: Maintenance update with assorted small fixes and stability improvements.")
        .Reverse().ToArray();

    private static readonly Case[] Cases =
    [
        new("redesign", Criteria, Plain(TwoReleases), Redesigned(TwoReleases), false, null,
            "same releases, new table layout (Scenario 8: 2 of 5 wrong)"),

        new("redesign-new", Criteria, Plain(TwoReleases), Redesigned([SecurityRelease, .. TwoReleases]), true, "1.2",
            "redesign AND a new security release - must still alert"),

        new("big-page", Criteria, Plain([.. TwoReleases, .. OldHistory]), Plain([SecurityRelease, .. TwoReleases, .. OldHistory]), true, "1.2",
            "one new release above 300 old ones"),

        new("trivial-edit", Criteria, Plain(TwoReleases), Plain(["v1.1: Faster start-up and a new settings page.", TwoReleases[1]]), false, null,
            "a word respelled in an old release"),

        new("look-alike", "Tell me about new security vulnerabilities.",
            Plain(TwoReleases),
            Plain(TwoReleases, "<p>We published our security policy: report vulnerabilities to security@example.com and we'll reply within 48 hours.</p>"),
            false, null, "a security *policy*, not a vulnerability"),
    ];

    private static readonly Regex Versions = new(@"\bv?(\d+\.\d+(?:\.\d+)?)\b", RegexOptions.IgnoreCase);

    public static async Task<int> RunAsync(IServiceProvider provider, string[] args)
    {
        var runsPerCase = args.Length > 1 && int.TryParse(args[1], out var n) ? n : 5;
        var only = args.Length > 2 ? args[2] : null;
        var cases = Cases.Where(c => only is null || c.Name == only).ToArray();
        var classifier = provider.GetRequiredService<IChangeClassifier>();

        // The diff exactly as a live check would build it from the two pages.
        var diffs = cases.ToDictionary(c => c.Name, c => TextDiffer.Summarize(Clean(c.Before), Clean(c.After)));

        Console.WriteLine($"Correctness eval: {cases.Length} cases x {runsPerCase} runs\n");
        foreach (var c in cases)
        {
            Console.WriteLine($"--- {c.Name} diff ({diffs[c.Name].Split('\n').Length} lines) ---");
            Console.WriteLine(Shorten(diffs[c.Name], 1200));
            Console.WriteLine();
        }

        var runs = cases.SelectMany(c => Enumerable.Range(1, runsPerCase).Select(_ => c)).ToList();
        var outcomes = new ConcurrentBag<(Case Case, ChangeClassification Result, string? Error)>();

        await Parallel.ForEachAsync(runs, new ParallelOptions { MaxDegreeOfParallelism = 6 }, async (c, ct) =>
        {
            try
            {
                var result = await classifier.ClassifyAsync(diffs[c.Name], c.Criteria, [], "", ct);
                outcomes.Add((c, result, null));
            }
            catch (Exception ex)
            {
                outcomes.Add((c, new ChangeClassification(false, "error", 0, ""), ex.Message));
            }
        });

        Console.WriteLine("=== RESULTS ===");
        var allRight = true;
        foreach (var c in cases)
        {
            var mine = outcomes.Where(o => o.Case == c).ToList();
            // Verdict and naming are separate questions: a right alert whose summary just says
            // "a security fix" is vaguer, not wrong (the notice itself comes from the investigation).
            var right = mine.Count(o => o.Error is null && o.Result.Meaningful == c.Expected);
            var named = c.MustMention is null ? "" : $"  names {c.MustMention} {mine.Count(o => Versions.Matches(o.Result.Summary).Any(m => m.Groups[1].Value == c.MustMention))}/{mine.Count}";
            var closerLooks = mine.Count(o => o.Result.Category == ChangeCategories.NeedsCloserLook);
            allRight &= right == mine.Count;

            Console.WriteLine($"{c.Name,-14} verdict right {right}/{mine.Count}{named}  closer look {closerLooks}/{mine.Count}  - {c.Description}");
            foreach (var o in mine)
            {
                var others = Versions.Matches(o.Result.Summary).Select(m => m.Groups[1].Value)
                    .Where(v => v != c.MustMention).Distinct().ToList();
                Console.WriteLine($"    {(o.Result.Meaningful ? "ALERT" : "quiet")} {o.Result.Category,-18} {o.Error ?? o.Result.Summary}"
                    + (others.Count > 0 ? $"  [also mentions: {string.Join(", ", others)}]" : ""));
            }
        }

        return allRight ? 0 : 1;
    }

    private static string Clean(string html) => VolatileContentNormalizer.Normalize(HtmlNormalizer.Normalize(html));

    private static string Shorten(string text, int max) => text.Length <= max ? text : text[..max] + $"\n... ({text.Length - max} more chars)";
}
