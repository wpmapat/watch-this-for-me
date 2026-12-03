using Microsoft.Extensions.Logging.Abstractions;
using WatchThisForMe.Core.Executions;
using WatchThisForMe.Core.Observations;
using WatchThisForMe.Core.Watches;
using WatchThisForMe.Infrastructure.Monitoring;
using WatchThisForMe.Tests.Fakes;
using Xunit;

namespace WatchThisForMe.Tests;

// Exercises the full check pipeline (fetch -> detect change -> classify -> save -> prune,
// plus the retry/dead-letter bookkeeping) against in-memory fakes - no Cosmos, OpenAI or network.
public class WatchCheckServiceTests
{
    private const string WatchId = "watch-1";

    private readonly InMemoryWatchRepository _watches = new();
    private readonly InMemoryObservationRepository _observations = new();
    private readonly InMemoryWatchExecutionRepository _executions = new();
    private readonly ScriptedSourceFetcher _site = new();
    private readonly FakeChangeClassifier _classifier = new();
    private readonly FakePageChecker _pageChecker = new();
    private readonly FakeEmbeddingGenerator _embeddings = new();
    private readonly WatchCheckService _service;

    public WatchCheckServiceTests()
    {
        _service = new WatchCheckService(
            _watches, _observations, _site, _classifier, _pageChecker, _embeddings,
            new FakeInterestProfileRepository(), _executions, TestNotifier.Create(_observations), NullLogger<WatchCheckService>.Instance);

        _watches.CreateAsync(new Watch
        {
            Id = WatchId,
            Name = "Test watch",
            UserRequest = "watch this",
            Source = "https://example.com/releases",
            SourceType = SourceType.WebPage,
            CheckFrequency = TimeSpan.FromHours(1),
            MeaningfulChangeCriteria = "New releases",
            NotificationPolicy = NotificationPolicy.OnlyMeaningfulChanges,
            NotificationChannel = NotificationChannel.Email,
            CreatedAt = DateTimeOffset.UtcNow
        }).Wait();
    }

    private async Task<Watch> CurrentWatch() => (await _watches.GetAsync(WatchId))!;

    // Runs a check that's expected to fail; the service records the failure, then rethrows.
    private async Task FailingCheck() =>
        await Assert.ThrowsAsync<HttpRequestException>(() => _service.CheckAsync(WatchId));

    // ---- Change detection ----

    [Fact]
    public async Task FirstCheck_SavesABaseline_WithoutClassifying()
    {
        _site.ThenReturns("v1.0 released");

        var result = await _service.CheckAsync(WatchId);

        Assert.NotNull(result);
        Assert.Null(result.DiffSummary);
        Assert.Single(_observations.All);
        Assert.Empty(_classifier.Calls);
        Assert.Equal(0, _embeddings.Calls);
    }

    // --- Page check: "is this the page the watch is about?" (Dec 3) ---

    [Fact]
    public async Task PageCheck_RunsOnTheFirstCheck_AndNotAgainForTheSameAddress()
    {
        _site.ThenReturns("v1.0 released").ThenReturns("v1.0 released").ThenReturns("v1.1 released");

        await _service.CheckAsync(WatchId);
        await _service.CheckAsync(WatchId);
        await _service.CheckAsync(WatchId);

        Assert.Equal(["https://example.com/releases"], _pageChecker.AddressesChecked);
        Assert.Null((await _watches.GetAsync(WatchId))!.PageCheckProblem);
    }

    [Fact]
    public async Task PageBrokenWhenTheWatchIsCreated_IsFlagged()
    {
        // A "not found" page that answers 200 - before Dec 3 it became the starting point unseen.
        _pageChecker.Result = new PageCheck(false, "It's a 'page not found' message.");
        _site.ThenReturns("Sorry, we couldn't find that page.");

        await _service.CheckAsync(WatchId);

        var watch = (await _watches.GetAsync(WatchId))!;
        Assert.Equal("It's a 'page not found' message.", watch.PageCheckProblem);
        Assert.Equal(WatchHealth.NeedsAttention, WatchSummaryFactory.Create(watch, await _executions.ListAsync(WatchId, 2), []).Health);
    }

    [Fact]
    public async Task NewRedirect_IsChecked_ThenNotAgain()
    {
        _site.ThenReturns("v1.0 released")
            .ThenRedirects("v1.0 released", "https://example.org/releases")
            .ThenRedirects("v1.0 released", "https://example.org/releases");

        await _service.CheckAsync(WatchId);
        await _service.CheckAsync(WatchId);
        await _service.CheckAsync(WatchId);

        Assert.Equal(["https://example.com/releases", "https://example.org/releases"], _pageChecker.AddressesChecked);
        var watch = (await _watches.GetAsync(WatchId))!;
        var summary = WatchSummaryFactory.Create(watch, await _executions.ListAsync(WatchId, 2), []);
        Assert.Equal(WatchHealth.Healthy, summary.Health); // a harmless move isn't a problem...
        Assert.StartsWith("Redirects to https://example.org/releases", summary.Note); // ...but worth knowing
    }

    [Fact]
    public async Task WrongPageVerdict_SurvivesLaterContentChanges()
    {
        // The change classifier only sees diffs and resets its own "unavailable" verdict on every
        // change - the page check's verdict must not go with it.
        _pageChecker.Result = new PageCheck(false, "The site's homepage, with no prices.");
        _classifier.Result = new ChangeClassification(false, "unrelated", 0.9, "Homepage banner changed.");
        _site.ThenRedirects("Welcome!", "https://example.com/").ThenRedirects("Welcome back!", "https://example.com/");

        await _service.CheckAsync(WatchId);
        await _service.CheckAsync(WatchId);

        Assert.Single(_classifier.Calls);
        Assert.Equal("The site's homepage, with no prices.", (await _watches.GetAsync(WatchId))!.PageCheckProblem);
    }

    [Fact]
    public async Task PageCheckFailing_DoesNotFailTheCheck_AndIsTriedAgainNextTime()
    {
        _pageChecker.FailWith = new HttpRequestException("OpenAI is down");
        _site.ThenReturns("v1.0 released").ThenReturns("v1.0 released");

        var first = await _service.CheckAsync(WatchId);
        _pageChecker.FailWith = null;
        await _service.CheckAsync(WatchId);

        Assert.NotNull(first);
        Assert.Equal(2, _pageChecker.AddressesChecked.Count);
        Assert.Equal("https://example.com/releases", (await _watches.GetAsync(WatchId))!.PageCheckedAddress);
    }

    [Fact]
    public async Task UnchangedPage_SavesNothingNew_AndDoesNotCallTheAI()
    {
        _site.ThenReturns("v1.0 released").ThenReturns("v1.0 released");

        await _service.CheckAsync(WatchId);
        await _service.CheckAsync(WatchId);

        Assert.Single(_observations.All);
        Assert.Empty(_classifier.Calls);
    }

    // An observation saved by an older cleanup. No version = v1 (whole page on one line);
    // v2 = one line per block, but random ids not masked yet.
    private Task SeedSnapshotFromBeforeTheUpgrade(string content, int? formatVersion = null) =>
        _observations.CreateAsync(new Observation
        {
            Id = "legacy-1",
            WatchId = WatchId,
            CheckedAt = DateTimeOffset.UtcNow.AddHours(-1),
            ContentHash = content,
            NormalizedContent = content,
            ContentFormatVersion = formatVersion,
            Changed = true
        });

    [Fact]
    public async Task V2SnapshotWithARandomId_IsUpgradedInPlace_SoTheMaskingIsNotAChange()
    {
        await SeedSnapshotFromBeforeTheUpgrade("Investors\nTrace Id: 504cbad79399f4f50a17dd1c0b188409", formatVersion: 2);
        _site.ThenReturns("Investors\nTrace Id: [ID]");

        var result = await _service.CheckAsync(WatchId);

        Assert.Equal(string.Empty, result!.DiffSummary);
        Assert.Empty(_classifier.Calls);
    }

    [Fact]
    public async Task V3GitHubSnapshot_IsUpgradedInPlace_SoMovedCountersAreNotAChange()
    {
        // Saved before Dec 2 with the raw counters; today's page has different numbers.
        await SeedSnapshotFromBeforeTheUpgrade("Issues 347 ( 347 )\nPull requests 12 ( 12 )\nv11.0.0", formatVersion: 3);
        _site.ThenReturns("Issues [COUNT]\nPull requests [COUNT]\nv11.0.0");

        var result = await _service.CheckAsync(WatchId);

        Assert.Equal(string.Empty, result!.DiffSummary);
        Assert.Empty(_classifier.Calls);
    }

    [Fact]
    public async Task V3GitHubSnapshot_ANewReleaseRightAfterTheUpgrade_IsStillCaught()
    {
        await SeedSnapshotFromBeforeTheUpgrade("Issues 347 ( 347 )\nv11.0.0", formatVersion: 3);
        _site.ThenReturns("Issues [COUNT]\nv11.0.1\nv11.0.0");

        var result = await _service.CheckAsync(WatchId);

        Assert.Equal("+ v11.0.1", result!.DiffSummary);
        Assert.Single(_classifier.Calls);
    }

    [Fact]
    public async Task V2Snapshot_ARealChangeRightAfterTheUpgrade_IsStillCaught()
    {
        // A "fresh baseline whenever the version is old" rule would swallow this release.
        await SeedSnapshotFromBeforeTheUpgrade("Releases\nv1.0", formatVersion: 2);
        _site.ThenReturns("Releases\nv1.1\nv1.0");

        var result = await _service.CheckAsync(WatchId);

        Assert.Equal("+ v1.1", result!.DiffSummary);
        Assert.Single(_classifier.Calls);
    }

    [Fact]
    public async Task FirstCheckAfterNormalizerUpgrade_SavesANewBaseline_WithoutCallingTheAI()
    {
        // Old snapshot: whole page on one line (old normalizer). New snapshot: one line per block.
        await SeedSnapshotFromBeforeTheUpgrade("Releases v1.0 Footer");
        _site.ThenReturns("Releases\nv1.0\nFooter");

        var result = await _service.CheckAsync(WatchId);

        Assert.Equal(2, _observations.All.Count);
        Assert.Null(result!.DiffSummary);
        Assert.Empty(_classifier.Calls);
    }

    [Fact]
    public async Task AfterTheNewBaseline_RealChangesAreDiffedLineByLine()
    {
        await SeedSnapshotFromBeforeTheUpgrade("Releases v1.0 Footer");
        _site.ThenReturns("Releases\nv1.0\nFooter")
             .ThenReturns("Releases\nv1.1\nv1.0\nFooter");

        await _service.CheckAsync(WatchId);
        var result = await _service.CheckAsync(WatchId);

        Assert.Equal("+ v1.1", result!.DiffSummary);
        Assert.Equal("+ v1.1", Assert.Single(_classifier.Calls).Diff);
    }

    [Fact]
    public async Task ChangedPage_IsClassifiedAgainstTheWatchCriteria_AndSaved()
    {
        _site.ThenReturns("v1.0 released").ThenReturns("v1.0 released\nv2.0 released");

        await _service.CheckAsync(WatchId);
        var result = await _service.CheckAsync(WatchId);

        var call = Assert.Single(_classifier.Calls);
        Assert.Contains("v2.0", call.Diff);
        Assert.Equal("New releases", call.Criteria);

        Assert.NotNull(result);
        Assert.True(result.Meaningful);
        Assert.Equal("new_release", result.Category);
        Assert.Equal("A new release was published.", result.ClassificationSummary);
        Assert.NotNull(result.Embedding);
        Assert.Equal(2, _observations.All.Count);
    }

    [Fact]
    public async Task KeepsOnlyTheTenMostRecentChanges()
    {
        for (var i = 1; i <= 12; i++)
        {
            _site.ThenReturns($"version {i}");
        }

        for (var i = 1; i <= 12; i++)
        {
            await _service.CheckAsync(WatchId);
        }

        var kept = _observations.All;
        Assert.Equal(10, kept.Count);
        Assert.Equal("version 12", kept[0].NormalizedContent);
        Assert.DoesNotContain(kept, o => o.NormalizedContent is "version 1" or "version 2");
    }

    [Fact]
    public async Task UnknownWatch_ReturnsNull_AndRecordsNoRun()
    {
        var result = await _service.CheckAsync("no-such-watch");

        Assert.Null(result);
        Assert.Empty(_executions.All);
    }

    // ---- Failure handling ----

    [Fact]
    public async Task FailedFetch_RecordsTheError_AndTheAttempt_ButNotASuccessfulCheck()
    {
        _site.ThenFails("No such host is known.");

        await FailingCheck();

        var run = Assert.Single(_executions.All);
        Assert.Equal(WatchExecutionStatus.Failed, run.Status);
        Assert.Equal("No such host is known.", run.ErrorMessage);
        Assert.NotNull(run.CompletedAt);

        // The Nov 17 scheduler fix: the attempt is persisted even though the run failed,
        // so the scheduler waits a full interval before retrying.
        var watch = await CurrentWatch();
        Assert.NotNull(watch.LastAttemptAt);
        Assert.Null(watch.LastCheckedAt);
        Assert.Equal(WatchStatus.Active, watch.Status);
    }

    [Fact]
    public async Task ThreeFailuresInARow_StopTheWatch()
    {
        _site.ThenFails().ThenFails().ThenFails();

        await FailingCheck();
        await FailingCheck();
        Assert.Equal(WatchStatus.Active, (await CurrentWatch()).Status);

        await FailingCheck();

        Assert.Equal(WatchStatus.DeadLettered, (await CurrentWatch()).Status);
        Assert.Equal([1, 2, 3], _executions.All.Select(e => e.AttemptNumber));
        Assert.All(_executions.All, e => Assert.Equal(WatchExecutionStatus.Failed, e.Status));
    }

    [Fact]
    public async Task ASuccessResetsTheFailureCount()
    {
        _site.ThenFails().ThenFails().ThenReturns("v1.0 released").ThenFails().ThenFails();

        await FailingCheck();
        await FailingCheck();
        await _service.CheckAsync(WatchId);
        await FailingCheck();
        await FailingCheck();

        // Four failures in total, but never three in a row - the watch must still be running.
        Assert.Equal(WatchStatus.Active, (await CurrentWatch()).Status);
        // The success is itself attempt 3 (third try since the last success); the count restarts
        // at 1 on the run after it.
        Assert.Equal([1, 2, 3, 1, 2], _executions.All.Select(e => e.AttemptNumber));
    }

    [Fact]
    public async Task ResumedWatch_GetsAFreshSetOfAttempts()
    {
        _site.ThenFails().ThenFails().ThenFails()   // stopped
             .ThenFails().ThenFails()               // after resume: 2 failures - must survive
             .ThenFails();                          // 3rd failure since resume - stopped again

        await FailingCheck();
        await FailingCheck();
        await FailingCheck();
        Assert.Equal(WatchStatus.DeadLettered, (await CurrentWatch()).Status);

        // What POST api/watches/{id}/resume does.
        var watch = await CurrentWatch();
        watch.Status = WatchStatus.Active;
        watch.ResumedAt = DateTimeOffset.UtcNow;
        await _watches.UpdateAsync(watch);

        await FailingCheck();
        await FailingCheck();
        Assert.Equal(WatchStatus.Active, (await CurrentWatch()).Status);

        await FailingCheck();
        Assert.Equal(WatchStatus.DeadLettered, (await CurrentWatch()).Status);
        Assert.Equal([1, 2, 3, 1, 2, 3], _executions.All.Select(e => e.AttemptNumber));
    }

    [Fact]
    public async Task ARetryAfterAFailure_IsRecordedAsRetrying_UntilItFinishes()
    {
        _site.ThenFails().ThenReturns("v1.0 released");

        await FailingCheck();
        await _service.CheckAsync(WatchId);

        var retry = _executions.All[1];
        Assert.Equal(2, retry.AttemptNumber);
        Assert.Equal(WatchExecutionStatus.Succeeded, retry.Status);
        Assert.NotNull((await CurrentWatch()).LastCheckedAt);
    }

    [Fact]
    public async Task SiteOutage_ThenRecovery_ComparesAgainstTheLastSnapshotBeforeTheOutage()
    {
        // Site works, goes down for two checks, comes back with two releases published meanwhile.
        _site.ThenReturns("v1.0 released")
             .ThenFails().ThenFails()
             .ThenReturns("v1.0 released\nv2.0 released\nv3.0 released");

        await _service.CheckAsync(WatchId);
        await FailingCheck();
        await FailingCheck();
        var result = await _service.CheckAsync(WatchId);

        // Picks up from where it left off: everything since the pre-outage snapshot arrives as
        // ONE combined change, classified once - not one change per release.
        Assert.NotNull(result);
        Assert.Contains("v2.0", result.DiffSummary);
        Assert.Contains("v3.0", result.DiffSummary);
        Assert.Single(_classifier.Calls);
        Assert.Equal(2, _observations.All.Count);

        // Recovery clears the trouble: still running, and the success is recorded.
        var watch = await CurrentWatch();
        Assert.Equal(WatchStatus.Active, watch.Status);
        Assert.Equal(WatchExecutionStatus.Succeeded, _executions.All[^1].Status);
    }

    [Fact]
    public async Task AIOutage_DoesNotLoseTheChange_ItIsClassifiedOnTheNextCheck()
    {
        _site.ThenReturns("v1.0 released")
             .ThenReturns("v1.0 released\nv2.0 released")
             .ThenReturns("v1.0 released\nv2.0 released");

        await _service.CheckAsync(WatchId);

        _classifier.FailWith = new HttpRequestException("OpenAI unavailable");
        await Assert.ThrowsAsync<AiUnavailableException>(() => _service.CheckAsync(WatchId));
        Assert.Single(_observations.All); // nothing half-saved

        _classifier.FailWith = null;
        var result = await _service.CheckAsync(WatchId);

        // The same page content is still compared against the old baseline, so the change
        // that arrived during the outage gets classified now rather than silently skipped.
        Assert.NotNull(result);
        Assert.True(result.Meaningful);
        Assert.Contains("v2.0", result.DiffSummary);
        Assert.Equal(2, _observations.All.Count);
    }

    // ---- AI outages must not stop watches (testing plan row 5) ----

    private async Task AiFailingCheck() =>
        await Assert.ThrowsAsync<AiUnavailableException>(() => _service.CheckAsync(WatchId));

    [Fact]
    public async Task AIOutage_LongerThanThreeChecks_DoesNotStopTheWatch()
    {
        // The page changed just before OpenAI went down for five checks in a row.
        _site.ThenReturns("v1.0 released");
        for (var i = 0; i < 6; i++)
        {
            _site.ThenReturns("v1.0 released\nv2.0 released");
        }

        await _service.CheckAsync(WatchId);
        _classifier.FailWith = new HttpRequestException("OpenAI unavailable");
        for (var i = 0; i < 5; i++)
        {
            await AiFailingCheck();
        }

        // Before the fix the third of these stopped the watch.
        Assert.Equal(WatchStatus.Active, (await CurrentWatch()).Status);
        var failures = _executions.All.Skip(1).ToList();
        Assert.All(failures, e => Assert.True(e.AiUnavailable));
        Assert.All(failures, e => Assert.Equal(1, e.AttemptNumber)); // never a "retry streak"

        // OpenAI is back: the change from before the outage is analysed, exactly once.
        _classifier.FailWith = null;
        var result = await _service.CheckAsync(WatchId);

        Assert.NotNull(result);
        Assert.Contains("v2.0", result.DiffSummary);
        Assert.Equal(2, _observations.All.Count);
        Assert.Equal(WatchExecutionStatus.Succeeded, _executions.All[^1].Status);
    }

    [Fact]
    public async Task AIOutage_DuringEmbedding_IsAlsoAnAiFailure()
    {
        _site.ThenReturns("v1.0 released").ThenReturns("v1.0 released\nv2.0 released");
        await _service.CheckAsync(WatchId);

        _embeddings.FailWith = new TimeoutException("embedding call timed out");
        await AiFailingCheck();

        Assert.True(_executions.All[^1].AiUnavailable);
        Assert.Single(_observations.All); // nothing half-saved
    }

    [Fact]
    public async Task AIFailure_BreaksAWebsiteFailureStreak()
    {
        // The website fails twice, then answers (but the AI is down), then fails twice more.
        // Never three WEBSITE failures in a row, so the watch must keep running.
        _site.ThenReturns("v1.0 released")
             .ThenFails().ThenFails()
             .ThenReturns("v1.0 released\nv2.0 released")
             .ThenFails().ThenFails();

        await _service.CheckAsync(WatchId);
        await FailingCheck();
        await FailingCheck();
        _classifier.FailWith = new HttpRequestException("OpenAI unavailable");
        await AiFailingCheck();
        await FailingCheck();
        await FailingCheck();

        Assert.Equal(WatchStatus.Active, (await CurrentWatch()).Status);
        Assert.Equal([1, 1, 2, 3, 1, 2], _executions.All.Select(e => e.AttemptNumber));
    }

    [Fact]
    public async Task WebsiteFailures_StillStopTheWatch_AfterAnAIFailure()
    {
        _site.ThenReturns("v1.0 released")
             .ThenReturns("v1.0 released\nv2.0 released")
             .ThenFails().ThenFails().ThenFails();

        await _service.CheckAsync(WatchId);
        _classifier.FailWith = new HttpRequestException("OpenAI unavailable");
        await AiFailingCheck();
        await FailingCheck();
        await FailingCheck();
        Assert.Equal(WatchStatus.Active, (await CurrentWatch()).Status);

        await FailingCheck();

        Assert.Equal(WatchStatus.DeadLettered, (await CurrentWatch()).Status);
    }

    [Theory]
    [InlineData(System.Net.HttpStatusCode.Unauthorized, "rejected our API key")]
    [InlineData(System.Net.HttpStatusCode.TooManyRequests, "out of credit")]
    [InlineData(System.Net.HttpStatusCode.ServiceUnavailable, "temporarily unavailable")]
    public async Task AIFailure_IsExplainedInPlainLanguage_OnTheDashboard(System.Net.HttpStatusCode status, string expected)
    {
        _site.ThenReturns("v1.0 released").ThenReturns("v1.0 released\nv2.0 released");
        await _service.CheckAsync(WatchId);

        _classifier.FailWith = new HttpRequestException("Response status code does not indicate success", null, status);
        await AiFailingCheck();

        var summary = WatchSummaryFactory.Create(await CurrentWatch(), [.. _executions.All.AsEnumerable().Reverse()], _observations.All);
        Assert.Equal(WatchHealth.NeedsAttention, summary.Health);
        Assert.Contains(expected, summary.LastError);
        Assert.Contains("will be analysed on the next check", summary.LastError);
    }

    // ---- The page moves, breaks or gets a new address (Scenario 8) ----

    private static readonly ChangeClassification NotFoundVerdict =
        new(false, ChangeCategories.PageUnavailable, 0.95, "The page now shows a 'Page not found' message.");

    [Fact]
    public async Task Redirect_IsRecordedOnTheWatch_AndClearedWhenItStops()
    {
        _site.ThenReturns("v1.0")
             .ThenRedirects("Welcome to Example Corp", "https://example.com/")
             .ThenReturns("v1.0");

        await _service.CheckAsync(WatchId);
        await _service.CheckAsync(WatchId);
        Assert.Equal("https://example.com/", (await CurrentWatch()).RedirectedTo);

        await _service.CheckAsync(WatchId);
        Assert.Null((await CurrentWatch()).RedirectedTo);
    }

    [Fact]
    public async Task NotFoundPage_FlagsTheWatch_AndIsNeverMeaningful()
    {
        _site.ThenReturns("v1.0").ThenReturns("Page not found").ThenReturns("Page not found");
        _classifier.Result = NotFoundVerdict with { Meaningful = true }; // even if the model says so

        await _service.CheckAsync(WatchId);
        var result = await _service.CheckAsync(WatchId);

        Assert.False(result!.Meaningful);
        Assert.Equal(NotFoundVerdict.Summary, (await CurrentWatch()).PageUnavailableReason);

        // Next check, same broken page: no new AI call, and the warning stays.
        await _service.CheckAsync(WatchId);
        Assert.Single(_classifier.Calls);
        Assert.Equal(NotFoundVerdict.Summary, (await CurrentWatch()).PageUnavailableReason);
    }

    [Fact]
    public async Task PageComesBack_IsComparedWithTheLastRealPage_NotTheErrorPage()
    {
        _site.ThenReturns("Releases\nv1.0")
             .ThenReturns("Down for maintenance")
             .ThenReturns("Releases\nv1.1\nv1.0");

        await _service.CheckAsync(WatchId);
        _classifier.Result = NotFoundVerdict;
        await _service.CheckAsync(WatchId);

        _classifier.Result = new(true, "new_release", 0.9, "v1.1 was released.");
        var result = await _service.CheckAsync(WatchId);

        // Only what's genuinely new since the last real page - not "Releases" and "v1.0" too.
        Assert.Equal("+ v1.1", result!.DiffSummary);
        Assert.Null((await CurrentWatch()).PageUnavailableReason);
    }

    [Fact]
    public async Task PageComesBackUnchanged_ClearsTheWarning_WithoutAnAICall()
    {
        _site.ThenReturns("Releases\nv1.0").ThenReturns("Page not found").ThenReturns("Releases\nv1.0");

        await _service.CheckAsync(WatchId);
        _classifier.Result = NotFoundVerdict;
        await _service.CheckAsync(WatchId);
        await _service.CheckAsync(WatchId);

        Assert.Single(_classifier.Calls); // only the "not found" page was classified
        Assert.Null((await CurrentWatch()).PageUnavailableReason);
    }

    [Fact]
    public async Task NewAddress_StartsAFreshBaseline_WithoutCallingTheAI()
    {
        _site.ThenReturns("Old site\nv1.0").ThenReturns("New site layout\nv1.0");

        await _service.CheckAsync(WatchId);

        var watch = await CurrentWatch();
        watch.Source = "https://example.com/new-releases";
        watch.SourceChangedAt = DateTimeOffset.UtcNow;
        await _watches.UpdateAsync(watch);

        var result = await _service.CheckAsync(WatchId);

        Assert.Null(result!.DiffSummary);
        Assert.Empty(_classifier.Calls);
    }
}
