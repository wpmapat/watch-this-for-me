namespace WatchThisForMe.Core.Sources;

// RedirectedTo: the final address when the site redirected the fetch somewhere other than the
// requested source (null when it didn't).
// Truncated: the page was too long to keep whole, so only its beginning is watched.
public record SourceSnapshot(string NormalizedContent, string ContentHash, DateTimeOffset FetchedAt, string? RedirectedTo = null, bool Truncated = false);
