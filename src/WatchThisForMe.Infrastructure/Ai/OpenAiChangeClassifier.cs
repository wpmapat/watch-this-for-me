using System.Text.Json;
using System.Text.RegularExpressions;
using WatchThisForMe.Core.Observations;

namespace WatchThisForMe.Infrastructure.Ai;

public partial class OpenAiChangeClassifier(OpenAiResponsesClient client) : IChangeClassifier
{
    private const string Instructions =
        "You are deciding whether a detected change to a monitored web page is actually meaningful to the "
        + "user, based on what they said they care about. A change can be real (the text genuinely differs) "
        + "without being meaningful - e.g. a typo fix, a reworded sentence with the same meaning, or a change "
        + "unrelated to the user's stated criteria. Judge strictly against the user's criteria, not just "
        + "whether anything changed. Pick a short category label (e.g. breaking_change, security_fix, "
        + "pricing_change, minor_wording, unrelated). Confidence is 0-1. Summary is one sentence explaining "
        + "what changed and why it does or doesn't matter. You may be shown similar past changes on this same "
        + "watch and how they were judged - use them to stay consistent (e.g. don't call this one meaningful "
        + "if a near-identical past change was judged not meaningful, and vice versa), but still judge this "
        + "diff on its own merits against the user's criteria rather than copying a past verdict blindly. "
        + "You may also be given the user's general interests, separate from this watch's own criteria - use "
        + "them only as color (e.g. to sharpen the summary or lean the confidence), never to override the "
        + "watch's own stated criteria for what counts as meaningful here. Watch for two specific traps: "
        + "(1) When a diff shows code-like signatures (e.g. `Type paramName`), check carefully whether it's "
        + "the TYPE or just the parameter NAME that changed - a type change is a real breaking change even if "
        + "the name stays the same, but a name-only change usually isn't. Also, prose describing existing "
        + "behavior in different words (e.g. calling the same data \"a list\" vs \"an array\") is not a type "
        + "change unless the diff shows an actual code signature changing. (2) When criteria asks about \"new\" "
        + "occurrences of something (new vulnerabilities, new releases, new incidents), require an actual new "
        + "instance of that thing - a change to the *process* for reporting or handling it (e.g. a new contact "
        + "method or portal) is not itself a new occurrence. (3) Sometimes the new content isn't the real page "
        + "at all: a \"page not found\" or error message, a maintenance notice, a sign-in or access-denied wall, "
        + "or an unrelated page (such as the site's homepage) that has replaced the content the user is "
        + "watching. Then use the category exactly \"" + ChangeCategories.PageUnavailable + "\", meaningful=false, "
        + "and say in the summary what the page shows instead. Do NOT use it for a redesign or reworded page "
        + "that still contains the content being watched - judge those normally. "
        // Seen live: VS Code's release page added only "1.149.1" and a link to its notes, which said
        // "addresses these security issues" - judged "not meaningful" from the diff alone, so the
        // investigation that would have opened the link never ran.
        // A first wording ("don't set it when the diff shows enough to judge") made the classifier stricter
        // everywhere: plain "v3.2.0 released" stopped counting for "new releases, breaking changes or
        // security fixes" (4-6 of 6 release examples wrong). This one only ever adds a closer look.
        + "needsCloserLook is a separate flag; it never changes how you judge meaningful. Set it to true only "
        + "when you'd otherwise answer meaningful=false, the diff adds a new item (a new version number, "
        + "release, advisory or post), and what the criteria asks about could be in that item's details, which "
        + "the diff doesn't show - e.g. just a version number and a link to its release notes. A closer look "
        + "with tools will then open the details and decide. Otherwise set it to false."
        + PromptInjectionGuard.Rules;

    private static readonly JsonElement Schema = JsonDocument.Parse("""
        {
          "type": "object",
          "properties": {
            "meaningful": { "type": "boolean" },
            "category": { "type": "string" },
            "confidence": { "type": "number" },
            "summary": { "type": "string" },
            "needsCloserLook": { "type": "boolean" }
          },
          "required": ["meaningful", "category", "confidence", "summary", "needsCloserLook"],
          "additionalProperties": false
        }
        """).RootElement.Clone();

    public async Task<ChangeClassification> ClassifyAsync(
        string diffSummary,
        string meaningfulChangeCriteria,
        IReadOnlyList<SimilarObservation> similarPastObservations,
        string userInterests,
        CancellationToken cancellationToken = default)
    {
        var pastContext = similarPastObservations.Count == 0
            ? "None."
            : string.Join("\n", similarPastObservations.Select(s =>
                $"- {s.CheckedAt:u} (judged meaningful: {s.Meaningful}, category: {s.Category}): {s.Summary}"));

        var input = $"""
            User's meaningful-change criteria: {meaningfulChangeCriteria}

            User's general interests (context only, doesn't override the criteria above): {(string.IsNullOrWhiteSpace(userInterests) ? "None stated." : userInterests)}

            Similar past changes on this watch:
            {pastContext}

            Diff of what changed:
            {PromptInjectionGuard.PrepareDiff(diffSummary)}
            """;

        var root = await client.CreateStructuredResponseAsync(Instructions, input, "change_classification", Schema, cancellationToken);
        return FromJson(root, diffSummary);
    }

    // "Can't tell from the diff" goes on to the investigation, as needs_closer_look - when the AI says
    // so, or when the diff itself shows the pattern (see OnlyLinksToItsDetails). An error page or a
    // change already judged meaningful keeps its own verdict.
    public static ChangeClassification FromJson(JsonElement root, string diffSummary)
    {
        var classification = new ChangeClassification(
            Meaningful: root.GetProperty("meaningful").GetBoolean(),
            Category: root.GetProperty("category").GetString()!,
            Confidence: root.GetProperty("confidence").GetDouble(),
            Summary: root.GetProperty("summary").GetString()!);

        var needsCloserLook = (root.TryGetProperty("needsCloserLook", out var flag) && flag.GetBoolean())
            || OnlyLinksToItsDetails(diffSummary);
        return needsCloserLook && !classification.Meaningful && classification.Category != ChangeCategories.PageUnavailable
            ? classification with { Meaningful = true, Category = ChangeCategories.NeedsCloserLook }
            : classification;
    }

    // A new version whose details are only a link: the diff adds a version number and a line that is
    // nothing but a web address (page text normally shows words, not bare links). Enforced in code
    // because the AI kept judging the link alone - VS Code 1.149.1 "doesn't mention security" in 4 of 4
    // eval runs across three wordings, while the linked notes said it fixed security issues. At worst
    // this costs one investigation, which then decides; it never sends a notice by itself.
    public static bool OnlyLinksToItsDetails(string diffSummary)
    {
        var added = diffSummary.Split('\n')
            .Where(line => line.StartsWith("+ ", StringComparison.Ordinal))
            .Select(line => line[2..].Trim())
            .ToList();

        return added.Any(line => VersionNumber().IsMatch(line))
            && added.Any(line => BareLink().IsMatch(line));
    }

    [GeneratedRegex(@"\bv?\d+\.\d+(\.\d+)?\b")]
    private static partial Regex VersionNumber();

    [GeneratedRegex(@"^https?://\S+$", RegexOptions.IgnoreCase)]
    private static partial Regex BareLink();
}
