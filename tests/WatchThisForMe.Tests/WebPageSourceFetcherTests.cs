using System.Net;
using WatchThisForMe.Core.Sources;
using WatchThisForMe.Infrastructure.Sources;
using Xunit;

namespace WatchThisForMe.Tests;

// Requires internet access.
public class WebPageSourceFetcherTests
{
    [Fact]
    public async Task FetchAsync_ReturnsNonEmptyNormalizedContentAndHash()
    {
        using var httpClient = new HttpClient();
        var fetcher = new WebPageSourceFetcher(httpClient);

        var snapshot = await fetcher.FetchAsync("https://example.com");

        Assert.False(string.IsNullOrWhiteSpace(snapshot.NormalizedContent));
        Assert.False(string.IsNullOrWhiteSpace(snapshot.ContentHash));
    }

    [Fact]
    public async Task FetchAsync_ProducesSameHashForUnchangedContent()
    {
        using var httpClient = new HttpClient();
        var fetcher = new WebPageSourceFetcher(httpClient);

        var first = await fetcher.FetchAsync("https://example.com");
        var second = await fetcher.FetchAsync("https://example.com");

        Assert.Equal(first.ContentHash, second.ContentHash);
    }
}

// No network: a stand-in HTTP handler plays the website, so status codes and redirects are exact.
public class WebPageSourceFetcherOfflineTests
{
    private const string Page = "https://example.com/releases";

    // Answers every request with the given status/body. finalAddress simulates HttpClient having
    // followed redirects: it records the address it ended up at on the response's request.
    private sealed class FakeSite(
        HttpStatusCode status, string body = "<p>v1.0</p>", string? finalAddress = null, Exception? fail = null,
        string contentType = "text/html", long? declaredLength = null)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (fail is not null)
            {
                throw fail;
            }

            var content = new StringContent(body, System.Text.Encoding.UTF8, contentType);
            if (declaredLength is not null)
            {
                content.Headers.ContentLength = declaredLength;
            }

            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = content,
                RequestMessage = new HttpRequestMessage(HttpMethod.Get, finalAddress ?? request.RequestUri!.ToString())
            });
        }
    }

    private static Task<SourceSnapshot> Fetch(FakeSite site, string source = Page) =>
        new WebPageSourceFetcher(new HttpClient(site)).FetchAsync(source);

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "The page wasn't found (404 Not Found). It may have moved or been removed - edit the watch's address.")]
    [InlineData(HttpStatusCode.Gone, "The page wasn't found (410 Gone). It may have moved or been removed - edit the watch's address.")]
    [InlineData(HttpStatusCode.Forbidden, "The site refused access (403 Forbidden). The page may need a sign-in, or the site may block automated checks.")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "The site is having problems (503 Service Unavailable). Usually temporary.")]
    public async Task ErrorStatus_GivesAFriendlyExplanation(HttpStatusCode status, string expected)
    {
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => Fetch(new FakeSite(status)));

        Assert.Equal(expected, ex.Message);
        Assert.Equal(status, ex.StatusCode);
    }

    [Fact]
    public async Task UnknownDomain_SaysToCheckTheAddress()
    {
        var dnsFailure = new HttpRequestException(HttpRequestError.NameResolutionError, "No such host is known.");

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => Fetch(new FakeSite(HttpStatusCode.OK, fail: dnsFailure)));

        Assert.StartsWith("The site's address couldn't be found", ex.Message);
    }

    [Fact]
    public async Task NoRedirect_HasNoRedirectedTo()
    {
        var snapshot = await Fetch(new FakeSite(HttpStatusCode.OK));

        Assert.Null(snapshot.RedirectedTo);
        Assert.Equal("v1.0", snapshot.NormalizedContent);
    }

    [Theory]
    [InlineData("https://example.com/")]                 // sent to the homepage
    [InlineData("https://example.com/releases/v2")]      // page moved
    [InlineData("https://other-site.com/releases")]      // different site
    [InlineData("https://example.com/releases/default-v2")] // not a default page, just starts like one
    public async Task RedirectToADifferentPage_IsReported(string finalAddress)
    {
        var snapshot = await Fetch(new FakeSite(HttpStatusCode.OK, finalAddress: finalAddress));

        Assert.Equal(finalAddress, snapshot.RedirectedTo);
    }

    [Theory]
    [InlineData("http://example.com/releases", "https://example.com/releases")]   // http -> https
    [InlineData("https://example.com/releases", "https://www.example.com/releases")]
    [InlineData("https://example.com/releases", "https://example.com/releases/")]
    [InlineData("https://example.com/releases", "https://EXAMPLE.com/releases")]
    [InlineData("https://www.microsoft.com/en-us/investor", "https://www.microsoft.com/en-us/investor/default")] // real, Nov 19
    [InlineData("https://example.com/releases", "https://example.com/releases/index.html")]
    [InlineData("https://example.com/releases/", "https://example.com/releases/Default.aspx")]
    [InlineData("https://example.com/releases/index.php", "https://example.com/releases")]
    public async Task HarmlessRedirect_IsNotReported(string source, string finalAddress)
    {
        var snapshot = await Fetch(new FakeSite(HttpStatusCode.OK, finalAddress: finalAddress), source);

        Assert.Null(snapshot.RedirectedTo);
    }

    // ---- Weird inputs (Dec 1): each used to be watched "successfully" or failed with gibberish ----

    [Theory]
    [InlineData("application/pdf", "This address is a PDF file, not a web page.")]
    [InlineData("image/png", "This address is an image, not a web page")]
    [InlineData("application/zip", "This address is a file (application/zip), not a web page")]
    public async Task NotAWebPage_IsRefused_InsteadOfReadingBinaryAsText(string contentType, string expectedStart)
    {
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => Fetch(new FakeSite(HttpStatusCode.OK, "%PDF-1.4 binary", contentType: contentType)));

        Assert.StartsWith(expectedStart, ex.Message);
    }

    [Theory]
    [InlineData("text/html")]
    [InlineData("TEXT/HTML")]
    [InlineData("application/xhtml+xml")]
    [InlineData("text/plain")]
    [InlineData("application/rss+xml")]  // feeds: refused by mistake on Dec 1, breaking RSS watches
    [InlineData("application/atom+xml")]
    [InlineData("application/xml")]
    [InlineData("text/xml")]
    public async Task WebPagesPlainTextAndFeeds_AreRead(string contentType)
    {
        var snapshot = await Fetch(new FakeSite(HttpStatusCode.OK, contentType: contentType));

        Assert.Equal("v1.0", snapshot.NormalizedContent);
    }

    [Fact]
    public async Task RssFeed_IsReadAsItsEntries_NotAsXml()
    {
        // Shaped like the real MSRC security feed.
        const string feed = """
            <?xml version="1.0" encoding="utf-8"?>
            <rss version="2.0"><channel>
              <title>MSRC Security Update Guide</title>
              <item Revision="1.0">
                <guid isPermaLink="false">CVE-2026-112732</guid>
                <link>https://msrc.microsoft.com/update-guide/vulnerability/CVE-2026-112732</link>
                <title>CVE-2026-112732 Microsoft Office Visio Remote Code Execution Vulnerability</title>
                <description>Information published.</description>
              </item>
            </channel></rss>
            """;

        var snapshot = await Fetch(new FakeSite(HttpStatusCode.OK, feed, contentType: "application/rss+xml"));

        Assert.Contains("CVE-2026-112732 Microsoft Office Visio Remote Code Execution Vulnerability", snapshot.NormalizedContent);
        Assert.Contains("Information published.", snapshot.NormalizedContent);
        Assert.DoesNotContain("<", snapshot.NormalizedContent);
    }

    [Fact]
    public async Task PageBuiltByJavaScript_IsRefused_SayingWhatWeSee()
    {
        const string app = "<html><body><div id='app'></div><noscript>You need to enable JavaScript to run this app.</noscript>"
            + "<script>document.getElementById('app').innerHTML = '<h2>v1.1</h2>';</script></body></html>";

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => Fetch(new FakeSite(HttpStatusCode.OK, app)));

        Assert.StartsWith("This page builds its content with JavaScript", ex.Message);
        Assert.Contains("You need to enable JavaScript to run this app.", ex.Message);
    }

    [Fact]
    public async Task ShortPageWithScripts_ThatHasRealText_IsStillWatched()
    {
        // A status page is short and has analytics scripts - it's a real page, not a JavaScript app.
        const string status = "<html><body><h1>All systems operational</h1><script>trackPageView();</script></body></html>";

        var snapshot = await Fetch(new FakeSite(HttpStatusCode.OK, status));

        Assert.Equal("All systems operational", snapshot.NormalizedContent);
    }

    [Fact]
    public async Task FullPage_WithAnEnableJavaScriptNotice_IsStillWatched()
    {
        var releases = string.Concat(Enumerable.Range(1, 20).Select(i => $"<h2>v1.{i}</h2><p>Bug fixes and improvements in release {i}.</p>"));
        var page = $"<html><body><noscript>Please enable JavaScript for the best experience.</noscript>{releases}<script>init();</script></body></html>";

        var snapshot = await Fetch(new FakeSite(HttpStatusCode.OK, page));

        Assert.Contains("v1.20", snapshot.NormalizedContent);
    }

    [Fact]
    public async Task VeryLongPage_KeepsTheTop_CutAtALineBreak_AndSaysSo()
    {
        var history = string.Concat(Enumerable.Range(0, 20_000).Select(i => $"<p>Release 0.{i}: assorted small fixes and stability improvements.</p>"));
        var page = $"<html><body><h2>v9.9</h2><p>Security fix for CVE-2026-1.</p>{history}</body></html>";

        var snapshot = await Fetch(new FakeSite(HttpStatusCode.OK, page));

        Assert.True(snapshot.Truncated);
        Assert.True(snapshot.NormalizedContent.Length <= WebPageSourceFetcher.MaxWatchedCharacters);
        Assert.StartsWith("v9.9\nSecurity fix for CVE-2026-1.", snapshot.NormalizedContent);
        Assert.EndsWith("stability improvements.", snapshot.NormalizedContent); // whole lines only
    }

    // Dec 2 note said ❤️ was saved garbled. Real sites: GitHub says "charset=utf-8"; the MSRC feed
    // and Microsoft investor page send no charset at all. Raw UTF-8 bytes, as a site sends them.
    [Theory]
    [InlineData("text/html; charset=utf-8")]
    [InlineData("text/html")]
    [InlineData("application/rss+xml")]
    public async Task Emoji_AndAccents_SurviveFetchingAndCleanup(string contentType)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes("<p>Thanks ❤️ to all 12 contributors - café über \U0001F680</p>");
        var site = new RawBytesSite(bytes, contentType);

        var snapshot = await new WebPageSourceFetcher(new HttpClient(site)).FetchAsync(Page);

        Assert.Contains("❤️", snapshot.NormalizedContent);
        Assert.Contains("café über \U0001F680", snapshot.NormalizedContent);
        Assert.DoesNotContain("â", snapshot.NormalizedContent); // "â", the first sign of UTF-8 read as Latin-1
    }

    private sealed class RawBytesSite(byte[] body, string contentType) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var content = new ByteArrayContent(body);
            content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(contentType);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content, RequestMessage = request });
        }
    }

    [Fact]
    public async Task NormalPage_IsNotMarkedAsCut()
    {
        Assert.False((await Fetch(new FakeSite(HttpStatusCode.OK))).Truncated);
    }

    [Fact]
    public async Task PageOver10MB_IsRefused_BeforeDownloadingIt()
    {
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            Fetch(new FakeSite(HttpStatusCode.OK, declaredLength: WebPageSourceFetcher.MaxDownloadBytes + 1)));

        Assert.StartsWith("This page is too big to watch (over 10 MB)", ex.Message);
    }

    [Fact]
    public async Task RedirectLoop_IsExplained_NotCalledAnError()
    {
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => Fetch(new FakeSite(HttpStatusCode.Found)));

        Assert.StartsWith("The page keeps redirecting us (302 Found", ex.Message);
        Assert.Contains("redirect loop", ex.Message);
    }

    public static TheoryData<Exception, string> ConnectionProblems => new()
    {
        { new Polly.Timeout.TimeoutRejectedException("The operation didn't complete within the allowed timeout of '00:00:30'."), "The site took too long to answer" },
        { new HttpRequestException(HttpRequestError.ConnectionError, "No connection could be made"), "Couldn't connect to the site" },
        { new HttpRequestException(HttpRequestError.ResponseEnded, "An error occurred while sending the request."), "The site closed the connection without sending the page" },
    };

    [Theory]
    [MemberData(nameof(ConnectionProblems))]
    public async Task ConnectionProblems_AreExplainedInPlainLanguage(Exception failure, string expectedStart)
    {
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => Fetch(new FakeSite(HttpStatusCode.OK, fail: failure)));

        Assert.StartsWith(expectedStart, ex.Message);
    }
}
