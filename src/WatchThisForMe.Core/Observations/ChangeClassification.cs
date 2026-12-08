namespace WatchThisForMe.Core.Observations;

public static class ChangeCategories
{
    // The new content isn't the real page any more: "not found", error, maintenance, sign-in
    // wall... Never meaningful; flags the watch so the user knows it isn't really watching.
    public const string PageUnavailable = "page_unavailable";

    // The change announces something that may match the criteria (a new release, advisory, post)
    // but its details aren't in the diff - only a version, title or link. Counted as meaningful so
    // the investigation runs: it can open the link, and its verdict is the final one.
    public const string NeedsCloserLook = "needs_closer_look";
}

public record ChangeClassification(
    bool Meaningful,
    string Category,
    double Confidence,
    string Summary);
