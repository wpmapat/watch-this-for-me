using System.Text.Json;
using System.Text.RegularExpressions;
using WatchThisForMe.Core.Watches;

namespace WatchThisForMe.Infrastructure.Ai;

public class OpenAiWatchRequestInterpreter(OpenAiResponsesClient client) : IWatchRequestInterpreter
{
    // Each rule below answers a real mistake seen on Dec 2 (TESTING.md Scenario 17).
    private const string Instructions =
        "Convert the user's natural-language monitoring request into a structured watch configuration.\n"
        + "- isWatchRequest: false if the text is not asking to keep an eye on some page, repo, feed or site "
        + "(e.g. 'make me a sandwich', 'hello'). Then fill the other fields with empty strings / defaults.\n"
        + "- source: always a full address starting with https:// (or http://). Never a bare name or 'owner/repo'.\n"
        + "- For a GitHub repo written as owner/repo: if the request is about releases, use "
        + "https://github.com/owner/repo/releases; about issues, https://github.com/owner/repo/issues. "
        + "Never the repo's main page, which changes with every commit.\n"
        + "- sourceGuessed: false only if the full address, the site's domain, or the GitHub owner/repo is "
        + "written in the request. If you had to pick or complete the address yourself, true.\n"
        + "- notificationPolicy: 'Always' only if the user explicitly asks to hear about every change "
        + "('any change', 'every update', 'whenever anything changes'). Otherwise 'OnlyMeaningfulChanges' - "
        + "words like 'critical', 'only', 'important', 'breaking' mean filtering, never 'Always'.\n"
        + "- name: short and descriptive. checkFrequencyMinutes: how urgent the request sounds "
        + "(1440 = daily if unspecified). investigationInstructions: null unless the request implies deeper "
        + "investigation is needed.";

    private static readonly JsonElement Schema = JsonDocument.Parse("""
        {
          "type": "object",
          "properties": {
            "isWatchRequest": { "type": "boolean" },
            "name": { "type": "string" },
            "source": { "type": "string" },
            "sourceGuessed": { "type": "boolean" },
            "sourceType": { "type": "string", "enum": ["WebPage", "GitHub", "Rss"] },
            "checkFrequencyMinutes": { "type": "integer" },
            "meaningfulChangeCriteria": { "type": "string" },
            "investigationInstructions": { "type": ["string", "null"] },
            "notificationPolicy": { "type": "string", "enum": ["Always", "OnlyMeaningfulChanges"] },
            "notificationChannel": { "type": "string", "enum": ["Email"] }
          },
          "required": ["isWatchRequest", "name", "source", "sourceGuessed", "sourceType", "checkFrequencyMinutes", "meaningfulChangeCriteria", "investigationInstructions", "notificationPolicy", "notificationChannel"],
          "additionalProperties": false
        }
        """).RootElement.Clone();

    public async Task<WatchDraft> InterpretAsync(string request, CancellationToken cancellationToken = default)
    {
        var root = await client.CreateStructuredResponseAsync(Instructions, request, "watch_draft", Schema, cancellationToken);
        return FromJson(root, request);
    }

    // Separate from the AI call so the rules applied to its answer can be tested without one.
    public static WatchDraft FromJson(JsonElement root, string request)
    {
        var investigationInstructions = root.GetProperty("investigationInstructions");
        var source = root.GetProperty("source").GetString()!.Trim();

        return new WatchDraft(
            Name: root.GetProperty("name").GetString()!,
            Source: source,
            SourceType: Enum.Parse<SourceType>(root.GetProperty("sourceType").GetString()!),
            CheckFrequency: TimeSpan.FromMinutes(root.GetProperty("checkFrequencyMinutes").GetInt32()),
            MeaningfulChangeCriteria: root.GetProperty("meaningfulChangeCriteria").GetString()!,
            InvestigationInstructions: investigationInstructions.ValueKind == JsonValueKind.Null
                ? null
                : investigationInstructions.GetString(),
            // Don't take the AI's word for "every change" either: on Dec 3 it still picked Always for
            // "Watch dotnet/runtime for new releases". Always stands only if the user asked for it.
            NotificationPolicy: Enum.Parse<NotificationPolicy>(root.GetProperty("notificationPolicy").GetString()!) == NotificationPolicy.Always
                && AsksForEveryChange(request)
                    ? NotificationPolicy.Always
                    : NotificationPolicy.OnlyMeaningfulChanges,
            NotificationChannel: Enum.Parse<NotificationChannel>(root.GetProperty("notificationChannel").GetString()!),
            IsWatchRequest: root.GetProperty("isWatchRequest").GetBoolean(),
            // Don't take the AI's word that it didn't guess: the site must really be in the sentence.
            SourceGuessed: root.GetProperty("sourceGuessed").GetBoolean() || !AddressAppearsIn(request, source));
    }

    private static readonly Regex EveryChangeWords = new(
        @"\b(any|every|all)\s+(single\s+)?(changes?|updates?|edits?)\b|\banything\s+changes\b|\bwhenever\s+(it|the\s+page|anything)\s+changes\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // True when the user explicitly asks to hear about every change ("any change at all",
    // "every update", "whenever anything changes") - the only case where notifying on
    // unimportant changes is what they want.
    public static bool AsksForEveryChange(string request) => EveryChangeWords.IsMatch(request);

    // True when the user's sentence names the address's site (its domain), or for GitHub the
    // owner/repo - so "Watch dotnet/runtime releases" -> github.com/dotnet/runtime/releases counts.
    public static bool AddressAppearsIn(string request, string source)
    {
        if (!Uri.TryCreate(source, UriKind.Absolute, out var uri) || uri.Host.Length == 0)
        {
            return false;
        }

        var text = request.ToLowerInvariant();
        var host = uri.Host.ToLowerInvariant();
        if (host.StartsWith("www."))
        {
            host = host[4..];
        }

        if (text.Contains(host))
        {
            return true;
        }

        var segments = uri.AbsolutePath.Trim('/').Split('/');
        return host == "github.com"
            && segments.Length >= 2
            && text.Contains($"{segments[0]}/{segments[1]}".ToLowerInvariant());
    }
}
