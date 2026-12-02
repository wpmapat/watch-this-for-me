using System.Net;
using Polly.Timeout;
using WatchThisForMe.Core.Sources;
using WatchThisForMe.Core.Watches;

namespace WatchThisForMe.Infrastructure.Sources;

public class WebPageSourceFetcher(HttpClient httpClient) : ISourceFetcher
{
    // Bigger downloads are refused (also enforced on the HttpClient, for pages that don't say
    // their size up front). Real release-notes pages are well under 1 MB.
    public const long MaxDownloadBytes = 10 * 1024 * 1024;

    // How much of a page's text is kept and compared. A stored snapshot has to fit in one
    // database item (2 MB), so a longer page is cut - at a line break, keeping the top, where
    // release notes and news put the newest entries.
    public const int MaxWatchedCharacters = 200_000;

    // A page with less text than this, that has scripts and mentions JavaScript, is taken to be
    // built in the browser ("You need to enable JavaScript to run this app") - we'd watch nothing.
    private const int TooLittleTextForARealPage = 300;

    public SourceType SourceType => SourceType.WebPage;

    public async Task<SourceSnapshot> FetchAsync(string source, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(source, cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            // These messages end up on the dashboard, so say what it means and what to do.
            throw new HttpRequestException(DescribeFailure(response), null, response.StatusCode);
        }

        if (NotAWebPage(response.Content.Headers.ContentType?.MediaType) is { } notAPage)
        {
            throw new HttpRequestException(notAPage);
        }

        if (response.Content.Headers.ContentLength > MaxDownloadBytes)
        {
            throw new HttpRequestException(TooBig);
        }

        var html = await ReadAsync(response, cancellationToken);
        var normalized = HtmlNormalizer.Normalize(html);

        if (LooksBuiltByJavaScript(html, normalized))
        {
            throw new HttpRequestException(
                "This page builds its content with JavaScript in the browser, which we can't run - all we see is: \""
                + Shorten(normalized) + "\". Look for a plain version of the page, or its RSS feed.");
        }

        var truncated = normalized.Length > MaxWatchedCharacters;
        if (truncated)
        {
            var cut = normalized.LastIndexOf('\n', MaxWatchedCharacters);
            normalized = normalized[..(cut > 0 ? cut : MaxWatchedCharacters)];
        }

        var stable = VolatileContentNormalizer.Normalize(normalized);
        var hash = ContentHasher.Compute(stable);

        // HttpClient follows redirects silently; RequestUri is where we actually ended up.
        var finalAddress = response.RequestMessage?.RequestUri;
        var redirectedTo = finalAddress is not null && !IsSamePage(source, finalAddress) ? finalAddress.ToString() : null;

        return new SourceSnapshot(stable, hash, DateTimeOffset.UtcNow, redirectedTo, truncated);
    }

    private const string TooBig = "This page is too big to watch (over 10 MB). Watch a smaller page, such as one listing just the latest releases.";

    private static async Task<string> ReadAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.ConfigurationLimitExceeded)
        {
            throw new HttpRequestException(TooBig, ex);
        }
    }

    // We can only read web pages, plain text and feeds (RSS/Atom are XML, so stripping the tags
    // leaves readable entries). Anything else would reach the AI as binary junk: a PDF's text is
    // compressed, an image has none. (Dec 2: feeds were missing here, which broke every RSS watch.)
    internal static string? NotAWebPage(string? mediaType) => mediaType?.ToLowerInvariant() switch
    {
        null or "text/html" or "application/xhtml+xml" or "text/plain" => null,
        "application/rss+xml" or "application/atom+xml" or "application/xml" or "text/xml" => null,
        "application/pdf" =>
            "This address is a PDF file, not a web page. We can only watch web pages for now - watch the page that links to the PDF instead.",
        { } type when type.StartsWith("image/", StringComparison.Ordinal) =>
            "This address is an image, not a web page, so there's no text to watch.",
        { } type => $"This address is a file ({type}), not a web page, so we can't read it. Watch the page that links to it instead."
    };

    internal static bool LooksBuiltByJavaScript(string html, string text) =>
        text.Length < TooLittleTextForARealPage
        && html.Contains("<script", StringComparison.OrdinalIgnoreCase)
        && text.Contains("javascript", StringComparison.OrdinalIgnoreCase);

    private static string Shorten(string text)
    {
        var oneLine = text.ReplaceLineEndings(" ").Trim();
        return oneLine.Length <= 120 ? oneLine : oneLine[..120] + "...";
    }

    private async Task<HttpResponseMessage> SendAsync(string source, CancellationToken cancellationToken)
    {
        try
        {
            return await httpClient.GetAsync(source, cancellationToken);
        }
        catch (HttpRequestException ex) when (SourceServiceCollectionExtensions.IsBlocked(ex))
        {
            throw new HttpRequestException(BlockedAddressException.FriendlyMessage, ex);
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.NameResolutionError)
        {
            throw new HttpRequestException(
                "The site's address couldn't be found (no such domain). Check the address for typos, or the site may no longer exist.",
                ex);
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.ConnectionError)
        {
            throw new HttpRequestException(
                "Couldn't connect to the site - it may be down or not accepting connections. Usually temporary.", ex);
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError is HttpRequestError.ResponseEnded or HttpRequestError.InvalidResponse)
        {
            throw new HttpRequestException(
                "The site closed the connection without sending the page. Usually temporary.", ex);
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.ConfigurationLimitExceeded)
        {
            throw new HttpRequestException(TooBig, ex);
        }
        catch (TimeoutRejectedException ex)
        {
            throw new HttpRequestException(
                "The site took too long to answer (we waited 30 seconds, trying more than once). It may be overloaded - usually temporary.", ex);
        }
    }

    private static string DescribeFailure(HttpResponseMessage response)
    {
        var code = $"{(int)response.StatusCode} {response.ReasonPhrase}".Trim();
        return response.StatusCode switch
        {
            HttpStatusCode.NotFound or HttpStatusCode.Gone =>
                $"The page wasn't found ({code}). It may have moved or been removed - edit the watch's address.",
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                $"The site refused access ({code}). The page may need a sign-in, or the site may block automated checks.",
            HttpStatusCode.TooManyRequests =>
                $"The site is limiting how often we can check ({code}). Usually temporary.",
            >= HttpStatusCode.MultipleChoices and < HttpStatusCode.BadRequest =>
                $"The page keeps redirecting us ({code}, still redirecting after many hops) - probably a redirect loop on the site. Open the address in a browser to check it.",
            >= HttpStatusCode.InternalServerError =>
                $"The site is having problems ({code}). Usually temporary.",
            _ => $"The site returned an error ({code})."
        };
    }

    // Same host and path = same page. Ignores http->https upgrades, "www.", a trailing slash,
    // host capitalisation and a folder's default page (/investor -> /investor/default), which
    // sites redirect to all the time without the page moving.
    internal static bool IsSamePage(string source, Uri final) =>
        Uri.TryCreate(source, UriKind.Absolute, out var requested)
        && string.Equals(WithoutWww(requested.Host), WithoutWww(final.Host), StringComparison.OrdinalIgnoreCase)
        && string.Equals(PagePath(requested), PagePath(final), StringComparison.Ordinal);

    private static readonly string[] DefaultPageNames = ["default", "default.aspx", "default.htm", "default.html", "index", "index.html", "index.htm", "index.php"];

    private static string PagePath(Uri address)
    {
        var path = address.AbsolutePath.TrimEnd('/');
        var lastSegment = path[(path.LastIndexOf('/') + 1)..];
        return DefaultPageNames.Contains(lastSegment, StringComparer.OrdinalIgnoreCase)
            ? path[..path.LastIndexOf('/')]
            : path;
    }

    private static string WithoutWww(string host) =>
        host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? host[4..] : host;
}
