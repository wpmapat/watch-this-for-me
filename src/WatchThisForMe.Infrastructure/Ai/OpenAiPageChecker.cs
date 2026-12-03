using System.Text.Json;
using WatchThisForMe.Core.Observations;

namespace WatchThisForMe.Infrastructure.Ai;

public class OpenAiPageChecker(OpenAiResponsesClient client) : IPageChecker
{
    // The start of a page says what it is (title, headings, first entries); no need to pay for all of it.
    internal const int MaxCharactersSent = 6000;

    private const string Instructions =
        "You are checking whether a web page is the right page for a monitoring watch, before the watch starts "
        + "comparing future versions of it. You get the address that was read and what the user wants to hear about. "
        + "looksRight=true when the page plausibly carries that kind of content - e.g. a releases list for a "
        + "'new releases' watch, a pricing table for a pricing watch - even if nothing relevant is on it today, "
        + "the wording differs, or the page has moved to a new address. "
        + "looksRight=false when it clearly isn't: a 'page not found' or error page, a maintenance notice, a sign-in "
        + "or access-denied wall, a cookie/consent screen with no content, the site's homepage or another general "
        + "page instead of the specific one, or a page about something else (e.g. watching API prices but the page "
        + "has no prices). If unsure, choose true - a false alarm on a good page is worse than a missed hint. "
        + "reason: one short sentence for the user saying what the page is; when looksRight=false, what it shows instead."
        + PromptInjectionGuard.Rules;

    private static readonly JsonElement Schema = JsonDocument.Parse("""
        {
          "type": "object",
          "properties": {
            "looksRight": { "type": "boolean" },
            "reason": { "type": "string" }
          },
          "required": ["looksRight", "reason"],
          "additionalProperties": false
        }
        """).RootElement.Clone();

    public async Task<PageCheck> CheckAsync(string pageText, string address, string meaningfulChangeCriteria, CancellationToken cancellationToken = default)
    {
        var start = pageText.Length <= MaxCharactersSent ? pageText : pageText[..MaxCharactersSent];
        var input = $"""
            Address read: {address}

            What the user wants to hear about: {meaningfulChangeCriteria}

            Start of the page's text ({start.Length:N0} of {pageText.Length:N0} characters):
            {PromptInjectionGuard.Fence(start)}
            """;

        var root = await client.CreateStructuredResponseAsync(Instructions, input, "page_check", Schema, cancellationToken);
        return new PageCheck(root.GetProperty("looksRight").GetBoolean(), root.GetProperty("reason").GetString()!);
    }
}
