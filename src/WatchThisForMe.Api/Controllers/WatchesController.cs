using Microsoft.AspNetCore.Mvc;
using WatchThisForMe.Api.Contracts;
using WatchThisForMe.Core.Executions;
using WatchThisForMe.Core.Notifications;
using WatchThisForMe.Core.Observations;
using WatchThisForMe.Core.Preferences;
using WatchThisForMe.Core.Watches;
using WatchThisForMe.Infrastructure.Embeddings;
using WatchThisForMe.Infrastructure.Monitoring;
using WatchThisForMe.Infrastructure.Sources;

namespace WatchThisForMe.Api.Controllers;

[ApiController]
[Route("api/watches")]
public class WatchesController(
    IWatchRepository repository,
    IObservationRepository observationRepository,
    WatchCheckService checkService,
    IWatchRequestInterpreter requestInterpreter,
    IInvestigationAgent investigationAgent,
    IInterestProfileRepository interestProfileRepository,
    IWatchExecutionRepository executionRepository,
    SourceAddressValidator sourceValidator,
    INotificationRepository notificationRepository) : ControllerBase
{
    // 400 with the reason in "detail", which the web app shows to the user.
    private async Task<ActionResult?> RejectBadSourceAsync(SourceType sourceType, string source, CancellationToken cancellationToken) =>
        await sourceValidator.ValidateAsync(sourceType, source, cancellationToken) is { } problem
            ? Problem(detail: problem, statusCode: StatusCodes.Status400BadRequest, title: "This address can't be watched")
            : null;

    [HttpPost]
    public async Task<ActionResult<Watch>> Create(CreateWatchRequest request, CancellationToken cancellationToken)
    {
        if (await RejectBadSourceAsync(request.SourceType, request.Source, cancellationToken) is { } rejected)
        {
            return rejected;
        }

        var watch = new Watch
        {
            Id = Guid.NewGuid().ToString(),
            Name = request.Name,
            UserRequest = request.UserRequest,
            Source = request.Source,
            SourceType = request.SourceType,
            CheckFrequency = request.CheckFrequency,
            MeaningfulChangeCriteria = request.MeaningfulChangeCriteria,
            InvestigationInstructions = request.InvestigationInstructions,
            NotificationPolicy = request.NotificationPolicy,
            NotificationChannel = request.NotificationChannel,
            CreatedAt = DateTimeOffset.UtcNow
        };

        var created = await repository.CreateAsync(watch, cancellationToken);
        return CreatedAtAction(nameof(Get), new { id = created.Id }, created);
    }

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<Watch>>> List(CancellationToken cancellationToken)
    {
        var watches = await repository.ListAsync(cancellationToken);
        return Ok(watches);
    }

    // Literal segment, so routing prefers it over the "{id}" template below.
    [HttpGet("summaries")]
    public async Task<ActionResult<IReadOnlyList<WatchSummary>>> ListSummaries(CancellationToken cancellationToken)
    {
        var watches = await repository.ListAsync(cancellationToken);

        // Per-watch lookups run in parallel; each is a small single-partition query.
        var summaries = await Task.WhenAll(watches.Select(async watch =>
        {
            var recentExecutionsTask = executionRepository.ListAsync(watch.Id, WatchSummaryFactory.RecentExecutionsNeeded, cancellationToken);
            var observationsTask = observationRepository.ListAsync(watch.Id, cancellationToken: cancellationToken);
            return WatchSummaryFactory.Create(watch, await recentExecutionsTask, await observationsTask);
        }));

        return Ok(summaries.OrderBy(s => s.Watch.Name, StringComparer.OrdinalIgnoreCase).ToList());
    }

    [HttpGet("{id}")]
    public async Task<ActionResult<Watch>> Get(string id, CancellationToken cancellationToken)
    {
        var watch = await repository.GetAsync(id, cancellationToken);
        return watch is null ? NotFound() : Ok(watch);
    }

    [HttpPut("{id}")]
    public async Task<ActionResult<Watch>> Update(string id, UpdateWatchRequest request, CancellationToken cancellationToken)
    {
        var existing = await repository.GetAsync(id, cancellationToken);
        if (existing is null)
        {
            return NotFound();
        }

        if ((existing.Source != request.Source || existing.SourceType != request.SourceType)
            && await RejectBadSourceAsync(request.SourceType, request.Source, cancellationToken) is { } rejected)
        {
            return rejected;
        }

        if (existing.Source != request.Source)
        {
            // A new address is a new page: start a fresh baseline, and forget warnings about the old one.
            existing.SourceChangedAt = DateTimeOffset.UtcNow;
            existing.RedirectedTo = null;
            existing.PageUnavailableReason = null;
            existing.PageCheckProblem = null; // the new address is checked on its first read
        }

        // Only the Edit form saves a watch, so the user has now seen (and kept or fixed) the address.
        existing.SourceGuessed = false;
        existing.Name = request.Name;
        existing.Source = request.Source;
        existing.SourceType = request.SourceType;
        existing.CheckFrequency = request.CheckFrequency;
        existing.MeaningfulChangeCriteria = request.MeaningfulChangeCriteria;
        existing.InvestigationInstructions = request.InvestigationInstructions;
        existing.NotificationPolicy = request.NotificationPolicy;
        existing.NotificationChannel = request.NotificationChannel;
        existing.Status = request.Status;

        var updated = await repository.UpdateAsync(existing, cancellationToken);
        return Ok(updated);
    }

    [HttpDelete("{id}")]
    public async Task<IActionResult> Delete(string id, CancellationToken cancellationToken)
    {
        var existing = await repository.GetAsync(id, cancellationToken);
        if (existing is null)
        {
            return NotFound();
        }

        // History first: if this fails part-way the watch still exists, so deleting it again
        // finishes the job instead of leaving orphaned records nobody can reach.
        await observationRepository.DeleteAllAsync(id, cancellationToken);
        await executionRepository.DeleteAllAsync(id, cancellationToken);
        await notificationRepository.DeleteAllAsync(id, cancellationToken);
        await repository.DeleteAsync(id, cancellationToken);
        return NoContent();
    }

    // Puts a Paused or Stopped (dead-lettered) watch back into service. Deliberately doesn't run
    // a check itself: the source may still be down, and resuming should succeed regardless -
    // the caller can follow up with POST {id}/check to try it straight away.
    [HttpPost("{id}/resume")]
    public async Task<ActionResult<Watch>> Resume(string id, CancellationToken cancellationToken)
    {
        var watch = await repository.GetAsync(id, cancellationToken);
        if (watch is null)
        {
            return NotFound();
        }

        if (watch.Status != WatchStatus.Active)
        {
            watch.Status = WatchStatus.Active;
            watch.ResumedAt = DateTimeOffset.UtcNow;
            watch = await repository.UpdateAsync(watch, cancellationToken);
        }

        return Ok(watch);
    }

    [HttpPost("{id}/check")]
    public async Task<ActionResult<Observation>> Check(string id, CancellationToken cancellationToken)
    {
        var observation = await checkService.CheckAsync(id, cancellationToken);
        return observation is null ? NotFound() : Ok(observation);
    }

    [HttpGet("{id}/observations")]
    public async Task<ActionResult<IReadOnlyList<Observation>>> ListObservations(string id, [FromQuery] int count = 10, CancellationToken cancellationToken = default)
    {
        var observations = await observationRepository.ListAsync(id, count, cancellationToken);
        return Ok(observations);
    }

    // The text the last check read ("What we see"). 204 when the watch hasn't read anything yet.
    [HttpGet("{id}/watched-text")]
    public async Task<ActionResult<WatchedText>> GetWatchedText(string id, CancellationToken cancellationToken)
    {
        var latest = await observationRepository.GetLatestAsync(id, cancellationToken);
        return latest is null ? NoContent() : Ok(WatchedText.From(latest));
    }

    [HttpGet("{id}/executions")]
    public async Task<ActionResult<IReadOnlyList<WatchExecution>>> ListExecutions(string id, [FromQuery] int count = 10, CancellationToken cancellationToken = default)
    {
        var executions = await executionRepository.ListAsync(id, count, cancellationToken);
        return Ok(executions);
    }

    [HttpPost("{id}/investigate")]
    public async Task<ActionResult<InvestigationResult>> Investigate(string id, CancellationToken cancellationToken)
    {
        var watch = await repository.GetAsync(id, cancellationToken);
        if (watch is null)
        {
            return NotFound();
        }

        var latest = await observationRepository.GetLatestAsync(id, cancellationToken);
        if (latest?.DiffSummary is null)
        {
            return BadRequest("No diff available to investigate yet - check this watch at least twice first.");
        }

        // Reuse latest.Embedding (already computed from its own classification summary during
        // the check) as the query - no need to call the embedding API again here.
        var history = await observationRepository.ListAsync(id, maxCount: 10, cancellationToken);
        var similarPast = latest.Embedding is { } embedding
            ? EmbeddingSimilarity.FindTopMatches(embedding, history.Where(o => o.Id != latest.Id), topN: 3)
            : [];

        var interestProfile = await interestProfileRepository.GetAsync(cancellationToken);

        var result = await investigationAgent.InvestigateAsync(
            id, watch.Source, latest.DiffSummary, watch.MeaningfulChangeCriteria, similarPast, interestProfile.Interests, cancellationToken);
        return Ok(result);
    }

    [HttpPost("from-natural-language")]
    public async Task<ActionResult<Watch>> CreateFromNaturalLanguage(InterpretWatchRequest request, CancellationToken cancellationToken)
    {
        var draft = await requestInterpreter.InterpretAsync(request.Request, cancellationToken);

        if (!draft.IsWatchRequest)
        {
            return Problem(
                detail: "That doesn't look like something to watch. Name a page, GitHub repo or feed, and what you care about - "
                    + "e.g. \"Watch dotnet/runtime releases and tell me about breaking changes\".",
                statusCode: StatusCodes.Status400BadRequest,
                title: "Not a watch request");
        }

        // The AI chose this address from the user's words, so it gets the same check.
        if (await RejectBadSourceAsync(draft.SourceType, draft.Source, cancellationToken) is { } rejected)
        {
            return rejected;
        }

        var watch = new Watch
        {
            Id = Guid.NewGuid().ToString(),
            Name = draft.Name,
            UserRequest = request.Request,
            Source = draft.Source,
            SourceType = draft.SourceType,
            SourceGuessed = draft.SourceGuessed,
            CheckFrequency = draft.CheckFrequency,
            MeaningfulChangeCriteria = draft.MeaningfulChangeCriteria,
            InvestigationInstructions = draft.InvestigationInstructions,
            NotificationPolicy = draft.NotificationPolicy,
            NotificationChannel = draft.NotificationChannel,
            CreatedAt = DateTimeOffset.UtcNow
        };

        var created = await repository.CreateAsync(watch, cancellationToken);
        return CreatedAtAction(nameof(Get), new { id = created.Id }, created);
    }
}
