namespace WatchThisForMe.Core.Observations;

// The text a watch actually read at its last successful check - what "What we see" shows, so
// you can tell a watch that's 🟢 but reading the wrong page (Dec 2: OpenAI pricing redirected to
// a page with no API prices) from one that's really watching what you asked for.
// IsErrorPage: the site answered with a "not found"/maintenance page instead of the real one.
public record WatchedText(DateTimeOffset CheckedAt, string Text, bool IsErrorPage)
{
    public static WatchedText From(Observation observation) => new(
        observation.CheckedAt,
        observation.NormalizedContent,
        observation.Category == ChangeCategories.PageUnavailable);
}
