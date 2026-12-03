using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using WatchThisForMe.Core.Notifications;
using WatchThisForMe.Core.Executions;
using WatchThisForMe.Core.Observations;
using WatchThisForMe.Core.Preferences;
using WatchThisForMe.Core.Sources;
using WatchThisForMe.Core.Watches;
using WatchThisForMe.Infrastructure.Notifications;

namespace WatchThisForMe.Tests.Fakes;

// In-memory stand-ins for the real dependencies, so pipeline tests run in milliseconds with no
// Cosmos, OpenAI or network. Stores copy objects on every write and read, like a real database:
// if code mutates an object but forgets to save it, the change is lost here too - so tests
// catch missing saves instead of hiding them behind shared references.

internal static class Copy
{
    public static T Of<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value))!;
}

public class InMemoryWatchRepository : IWatchRepository
{
    private readonly Dictionary<string, Watch> _watches = [];

    public Task<Watch> CreateAsync(Watch watch, CancellationToken cancellationToken = default)
    {
        _watches[watch.Id] = Copy.Of(watch);
        return Task.FromResult(Copy.Of(watch));
    }

    public Task<Watch?> GetAsync(string id, CancellationToken cancellationToken = default) =>
        Task.FromResult(_watches.TryGetValue(id, out var w) ? Copy.Of(w) : null);

    public Task<IReadOnlyList<Watch>> ListAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Watch>>(_watches.Values.Select(Copy.Of).ToList());

    public Task<Watch> UpdateAsync(Watch watch, CancellationToken cancellationToken = default)
    {
        _watches[watch.Id] = Copy.Of(watch);
        return Task.FromResult(Copy.Of(watch));
    }

    public Task DeleteAsync(string id, CancellationToken cancellationToken = default)
    {
        _watches.Remove(id);
        return Task.CompletedTask;
    }
}

// Insertion order stands in for CheckedAt order (most recent first on reads, as Cosmos returns
// them), so ordering doesn't depend on two checks getting distinct clock readings.
public class InMemoryObservationRepository : IObservationRepository
{
    private readonly List<Observation> _observations = [];

    public IReadOnlyList<Observation> All => _observations.AsEnumerable().Reverse().Select(Copy.Of).ToList();

    public Task<Observation> CreateAsync(Observation observation, CancellationToken cancellationToken = default)
    {
        _observations.Add(Copy.Of(observation));
        return Task.FromResult(Copy.Of(observation));
    }

    public Task<Observation?> GetLatestAsync(string watchId, CancellationToken cancellationToken = default) =>
        Task.FromResult(_observations.LastOrDefault(o => o.WatchId == watchId) is { } o ? Copy.Of(o) : null);

    public Task<IReadOnlyList<Observation>> ListAsync(string watchId, int? maxCount = null, CancellationToken cancellationToken = default)
    {
        var mostRecentFirst = _observations.Where(o => o.WatchId == watchId).Reverse();
        if (maxCount is { } max)
        {
            mostRecentFirst = mostRecentFirst.Take(max);
        }

        return Task.FromResult<IReadOnlyList<Observation>>(mostRecentFirst.Select(Copy.Of).ToList());
    }

    public Task<Observation> UpdateAsync(Observation observation, CancellationToken cancellationToken = default)
    {
        var index = _observations.FindIndex(o => o.Id == observation.Id && o.WatchId == observation.WatchId);
        _observations[index] = Copy.Of(observation); // throws if missing, like Cosmos' Replace
        return Task.FromResult(Copy.Of(observation));
    }

    public Task DeleteAsync(string id, string watchId, CancellationToken cancellationToken = default)
    {
        _observations.RemoveAll(o => o.Id == id && o.WatchId == watchId);
        return Task.CompletedTask;
    }

    public Task DeleteAllAsync(string watchId, CancellationToken cancellationToken = default)
    {
        _observations.RemoveAll(o => o.WatchId == watchId);
        return Task.CompletedTask;
    }
}

public class InMemoryWatchExecutionRepository : IWatchExecutionRepository
{
    private readonly List<WatchExecution> _executions = [];

    // Oldest first - reads naturally as "what happened, in order" in test assertions.
    public IReadOnlyList<WatchExecution> All => _executions.Select(Copy.Of).ToList();

    public Task<WatchExecution> CreateAsync(WatchExecution execution, CancellationToken cancellationToken = default)
    {
        _executions.Add(Copy.Of(execution));
        return Task.FromResult(Copy.Of(execution));
    }

    public Task<WatchExecution> UpdateAsync(WatchExecution execution, CancellationToken cancellationToken = default)
    {
        var index = _executions.FindIndex(e => e.Id == execution.Id);
        _executions[index] = Copy.Of(execution);
        return Task.FromResult(Copy.Of(execution));
    }

    public Task<IReadOnlyList<WatchExecution>> ListAsync(string watchId, int? maxCount = null, CancellationToken cancellationToken = default)
    {
        var mostRecentFirst = _executions.Where(e => e.WatchId == watchId).Reverse();
        if (maxCount is { } max)
        {
            mostRecentFirst = mostRecentFirst.Take(max);
        }

        return Task.FromResult<IReadOnlyList<WatchExecution>>(mostRecentFirst.Select(Copy.Of).ToList());
    }

    public Task DeleteAllAsync(string watchId, CancellationToken cancellationToken = default)
    {
        _executions.RemoveAll(e => e.WatchId == watchId);
        return Task.CompletedTask;
    }
}

// A website whose responses are scripted in advance: each fetch takes the next queued
// result - page text, or an exception to simulate the site being unreachable.
public class ScriptedSourceFetcher : ISourceFetcher
{
    private readonly Queue<Func<SourceSnapshot>> _responses = new();

    public SourceType SourceType => SourceType.WebPage;

    public ScriptedSourceFetcher ThenReturns(string content)
    {
        // The content itself serves as its hash - identical text, identical hash.
        _responses.Enqueue(() => new SourceSnapshot(content, content, DateTimeOffset.UtcNow));
        return this;
    }

    // The site answered, but only after redirecting somewhere other than the watched address.
    public ScriptedSourceFetcher ThenRedirects(string content, string redirectedTo)
    {
        _responses.Enqueue(() => new SourceSnapshot(content, content, DateTimeOffset.UtcNow, redirectedTo));
        return this;
    }

    public ScriptedSourceFetcher ThenFails(string message = "No such host is known.")
    {
        _responses.Enqueue(() => throw new HttpRequestException(message));
        return this;
    }

    public Task<SourceSnapshot> FetchAsync(string source, CancellationToken cancellationToken = default) =>
        _responses.Count == 0
            ? throw new InvalidOperationException("Test fetched more times than it scripted responses for.")
            : Task.FromResult(_responses.Dequeue()());
}

public class FakeChangeClassifier : IChangeClassifier
{
    public List<(string Diff, string Criteria)> Calls { get; } = [];

    public ChangeClassification Result { get; set; } = new(true, "new_release", 0.9, "A new release was published.");

    // When set, every call throws this - simulates the AI service being down.
    public Exception? FailWith { get; set; }

    public Task<ChangeClassification> ClassifyAsync(
        string diffSummary,
        string meaningfulChangeCriteria,
        IReadOnlyList<SimilarObservation> similarPastObservations,
        string userInterests,
        CancellationToken cancellationToken = default)
    {
        Calls.Add((diffSummary, meaningfulChangeCriteria));
        return FailWith is not null ? throw FailWith : Task.FromResult(Result);
    }
}

public class FakePageChecker : IPageChecker
{
    public List<string> AddressesChecked { get; } = [];

    public PageCheck Result { get; set; } = new(true, "A list of releases.");

    // When set, every call throws this - simulates the AI service being down.
    public Exception? FailWith { get; set; }

    public Task<PageCheck> CheckAsync(string pageText, string address, string meaningfulChangeCriteria, CancellationToken cancellationToken = default)
    {
        AddressesChecked.Add(address);
        return FailWith is not null ? throw FailWith : Task.FromResult(Result);
    }
}

public class FakeEmbeddingGenerator : IEmbeddingGenerator
{
    public int Calls { get; private set; }

    // When set, every call throws this - simulates the AI service being down.
    public Exception? FailWith { get; set; }

    public Task<float[]> GenerateAsync(string text, CancellationToken cancellationToken = default)
    {
        Calls++;
        return FailWith is not null ? throw FailWith : Task.FromResult(new[] { 1f, 0f, 0f });
    }
}

public class FakeInterestProfileRepository : IInterestProfileRepository
{
    public Task<InterestProfile> GetAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new InterestProfile { Interests = "security fixes" });

    public Task<InterestProfile> UpdateAsync(InterestProfile profile, CancellationToken cancellationToken = default) =>
        Task.FromResult(profile);
}

public class InMemoryNotificationRepository : INotificationRepository
{
    private readonly List<WatchNotification> _notifications = [];

    public IReadOnlyList<WatchNotification> All => _notifications.Select(Copy.Of).ToList();

    // Like Cosmos' Create: a second notice with the same Id is refused.
    public Task<bool> TryCreateAsync(WatchNotification notification, CancellationToken cancellationToken = default)
    {
        if (_notifications.Any(n => n.Id == notification.Id && n.WatchId == notification.WatchId))
        {
            return Task.FromResult(false);
        }

        _notifications.Add(Copy.Of(notification));
        return Task.FromResult(true);
    }

    public Task<WatchNotification?> GetAsync(string id, string watchId, CancellationToken cancellationToken = default) =>
        Task.FromResult(_notifications.FirstOrDefault(n => n.Id == id && n.WatchId == watchId) is { } n ? Copy.Of(n) : null);

    public Task<IReadOnlyList<WatchNotification>> ListRecentAsync(int maxCount, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<WatchNotification>>(_notifications.OrderByDescending(n => n.CreatedAt).Take(maxCount).Select(Copy.Of).ToList());

    public Task DeleteAllAsync(string watchId, CancellationToken cancellationToken = default)
    {
        _notifications.RemoveAll(n => n.WatchId == watchId);
        return Task.CompletedTask;
    }
}

// Plays the investigating agent: agrees the change matters (and writes a notice) unless told otherwise.
public class FakeInvestigationAgent : IInvestigationAgent
{
    public int Calls { get; private set; }

    public bool AgreesItMatters { get; set; } = true;

    // When set, every call throws this - simulates the AI service being down.
    public Exception? FailWith { get; set; }

    // Lets a test hold the agent mid-investigation (to overlap two checks).
    public Func<Task>? BeforeAnswering { get; set; }

    public async Task<InvestigationResult> InvestigateAsync(
        string watchId, string source, string diffSummary, string meaningfulChangeCriteria,
        IReadOnlyList<SimilarObservation> similarPastObservations, string userInterests,
        CancellationToken cancellationToken = default)
    {
        Calls++;
        if (BeforeAnswering is not null)
        {
            await BeforeAnswering();
        }

        if (FailWith is not null)
        {
            throw FailWith;
        }

        return AgreesItMatters
            ? new InvestigationResult(
                new ChangeClassification(true, "new_release", 0.95, "Confirmed: a new release."),
                new Notification("v2.0 was released.", "You asked about new releases.", 0.95, [new EvidenceItem("diff", diffSummary)]))
            : new InvestigationResult(new ChangeClassification(false, "cosmetic", 0.8, "Only the layout changed."), null);
    }
}

public static class TestNotifier
{
    public static NotificationService Create(
        IObservationRepository observations, INotificationRepository? notifications = null, IInvestigationAgent? agent = null) =>
        new(observations, notifications ?? new InMemoryNotificationRepository(), agent ?? new FakeInvestigationAgent(),
            new FakeInterestProfileRepository(), NullLogger<NotificationService>.Instance);
}
